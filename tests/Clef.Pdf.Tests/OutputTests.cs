using System.Buffers;
using System.Text;

namespace Clef.Pdf.Tests;

public class OutputTests
{
    private static void Draw(PdfWriter pdf, int pages = 5)
    {
        for (var i = 0; i < pages; i++)
        {
            var page = pdf.BeginPage(300, 200);
            page.DrawText(TestData.Regular, 12, 10, 50, $"Page {i}", PdfColor.Black);
            page.Finish();
        }
    }

    private static readonly byte[] Expected = TestData.Pdf(pdf => Draw(pdf));

    [Test]
    public void AllTargetsGetTheSameFile()
    {
        var buffer = new ArrayBufferWriter<byte>();

        using (var pdf = new PdfWriter(buffer))
        {
            Draw(pdf);
            pdf.Finish();
        }

        Assert.That(buffer.WrittenSpan.ToArray(), Is.EqualTo(Expected));

        var late = new MemoryStream();

        using (var pdf = new PdfWriter(late, new PdfWriterOptions { AutoFlush = false }))
        {
            Draw(pdf);
            Assert.That(late.Length, Is.Zero);
            pdf.Finish();
        }

        Assert.That(late.ToArray(), Is.EqualTo(Expected));
        Assert.That(Mutool.Pages(Expected), Is.EqualTo(new[] { "Page 0", "Page 1", "Page 2", "Page 3", "Page 4" }));
    }

    [Test]
    public async Task AsynchronousOutputIsTheSame()
    {
        var output = new CheckedStream { Asynchronous = true };

        await using (output)
        {
            using var pdf = new PdfWriter(output, new PdfWriterOptions { AutoFlush = false });

            for (var i = 0; i < 5; i++)
            {
                var page = pdf.BeginPage(300, 200);
                page.DrawText(TestData.Regular, 12, 10, 50, $"Page {i}", PdfColor.Black);
                page.Finish();
                await pdf.FlushAsync();
            }

            await pdf.FinishAsync();
        }

        Assert.That(output.Written.ToArray(), Is.EqualTo(Expected));
        Assert.That(output.Writes, Is.GreaterThan(3));
#if !OLD_LIBRARY
        Assert.That(output.FromArrays, Is.Zero, "the memory of the engine, not a managed copy");
#endif
    }

    /// <summary>A stream that holds on to the memory after the end gets an exception from it, not other bytes.</summary>
    [Test]
    public async Task MemoryThatIsKeptTooLongThrows()
    {
#if OLD_LIBRARY
        Assert.Ignore("Copies into an array.");
#endif
        var output = new CheckedStream { Asynchronous = true };

        using (var pdf = new PdfWriter(output, new PdfWriterOptions { AutoFlush = false }))
        {
            Draw(pdf);
            await pdf.FinishAsync();
        }

        var last = output.Last;
        Assert.That(() => last.Span.Length, Throws.InstanceOf<ObjectDisposedException>());
        Assert.That(() => last.Pin(), Throws.InstanceOf<ObjectDisposedException>());
    }

    [Test]
    public async Task OtherCallsWaitForTheAsynchronousOne()
    {
        var output = new CheckedStream { Asynchronous = true, Gate = new TaskCompletionSource() };
        var pdf = new PdfWriter(output, new PdfWriterOptions { AutoFlush = false });
        var page = pdf.BeginPage(300, 200);
        Draw(pdf);
        var flush = pdf.FlushAsync();
        Assert.That(flush.IsCompleted, Is.False);
        Assert.That(() => pdf.BeginPage(1, 1), Throws.InvalidOperationException);
        Assert.That(page.Finish, Throws.InvalidOperationException);

        // Drawing goes on, and the page can be finished later.
        page.FillRectangle(0, 0, 10, 10, PdfColor.Black);
        output.Gate.SetResult();
        await flush;
        page.Finish();
        await pdf.FinishAsync();
        pdf.Dispose();
        Assert.That(Mutool.Draw(output.Written.ToArray()), Has.Length.EqualTo(6));
    }

    /// <summary>The memory stays until the stream has it all.</summary>
    [Test]
    public async Task DisposeDuringAnAsynchronousCall()
    {
        var output = new CheckedStream { Asynchronous = true, Gate = new TaskCompletionSource() };
        var pdf = new PdfWriter(output, new PdfWriterOptions { AutoFlush = false }, leaveOpen: false);
        Draw(pdf);
        var flush = pdf.FlushAsync();
        pdf.Dispose();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Assert.That(output.IsClosed, Is.False);
        output.Gate.SetResult();
        await flush;
        Assert.That(output.IsClosed);
        Assert.That(output.Written.ToArray(), Is.EqualTo(Expected[..(int)output.Written.Length]));
        Assert.That(() => pdf.BeginPage(1, 1), Throws.InstanceOf<ObjectDisposedException>());
    }

    [Test]
    public void AStreamThatFailsEndsTheDocument([Values] bool asynchronous)
    {
        var output = new CheckedStream { FailAfter = 2, Asynchronous = asynchronous };
        using var pdf = new PdfWriter(output, new PdfWriterOptions { AutoFlush = !asynchronous });
        var failed = false;

        for (var i = 0; i < 10 && !failed; i++)
        {
            var page = pdf.BeginPage(300, 200);
            page.DrawText(TestData.Regular, 12, 10, 50, "x", PdfColor.Black);

            try
            {
                page.Finish();

                if (asynchronous)
                    pdf.FlushAsync().GetAwaiter().GetResult();
            }
            catch (IOException exception)
            {
                Assert.That(exception.Message, Is.EqualTo("disk full"));
                failed = true;
            }
        }

        Assert.That(failed);
        var later = Assert.Throws<InvalidOperationException>(() => pdf.BeginPage(1, 1));
        Assert.That(later!.InnerException, Is.InstanceOf<IOException>());
        Assert.That(pdf.Finish, Throws.InvalidOperationException);
    }

    /// <summary>The engine has written the end of the file, so another try cannot help.</summary>
    [Test]
    public void AStreamThatFailsWhenItIsFlushed([Values] bool asynchronous)
    {
        using var pdf = new PdfWriter(new CheckedStream { FailToFlush = true, Asynchronous = asynchronous }, new PdfWriterOptions { AutoFlush = !asynchronous });
        Draw(pdf);

        if (asynchronous)
            Assert.That(async () => await pdf.FinishAsync(), Throws.InstanceOf<IOException>());
        else
            Assert.That(pdf.Finish, Throws.InstanceOf<IOException>());

        Assert.That(Assert.Throws<InvalidOperationException>(pdf.Finish)!.InnerException, Is.InstanceOf<IOException>());
    }

    [Test]
    public void ACanceledCallThatHasNotStartedChangesNothing()
    {
        using var pdf = new PdfWriter(new MemoryStream());
        Draw(pdf);
        Assert.That(async () => await pdf.FinishAsync(new CancellationToken(true)), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(async () => await pdf.FlushAsync(new CancellationToken(true)), Throws.InstanceOf<OperationCanceledException>());
        pdf.Finish();
    }

    /// <summary>The stream is code of others.</summary>
    [Test]
    public void AStreamThatCallsTheWriter()
    {
        PdfWriter? pdf = null;
        var refused = 0;
        var output = new CheckedStream
        {
            OnWrite = () =>
            {
                try
                {
                    pdf!.BeginPage(1, 1);
                }
                catch (InvalidOperationException)
                {
                    refused++;
                }
            },
        };
        pdf = new PdfWriter(output);
        Draw(pdf);
        pdf.Finish();
        Assert.That(refused, Is.GreaterThan(0));
        Assert.That(output.Written.ToArray(), Is.EqualTo(Expected));

        output = new CheckedStream { OnWrite = () => pdf!.Dispose() };
        pdf = new PdfWriter(output);
        Assert.That(() => Draw(pdf), Throws.InstanceOf<ObjectDisposedException>());
        Assert.That(output.Written.ToArray(), Is.EqualTo(Expected[..(int)output.Written.Length]));
    }

    private static readonly byte[] Photo = TestData.ImageFile("size-130x9.jpg");

    private static void DrawPhotos(PdfWriter pdf)
    {
        for (var i = 0; i < 3; i++)
        {
            var image = pdf.AddImage(Photo);
            var page = pdf.BeginPage(300, 200);
            page.DrawText(TestData.Regular, 12, 10, 50, $"Page {i}", PdfColor.Black);
            page.DrawImage(image, 0, 0, 130, 9);
            page.Finish();
        }
    }

    /// <summary>The library does not copy it, and the file is the same as when it does.</summary>
    [Test]
    public void AJpegFileGoesStraightToTheStream([Values] bool pdfA, [Values(1, 4)] int threads)
    {
        var output = new CheckedStream { Known = Photo };

        using (var pdf = new PdfWriter(output, new PdfWriterOptions { PdfA = pdfA, MaxParallelism = threads }))
        {
            DrawPhotos(pdf);
            pdf.Finish();
        }

        var copied = TestData.Pdf(DrawPhotos, new PdfWriterOptions { PdfA = pdfA, MaxParallelism = threads, AutoFlush = false });
        Assert.That(output.Written.ToArray(), Is.EqualTo(copied));
        Assert.That(Mutool.Draw(copied), Has.Length.EqualTo(3));
#if !OLD_LIBRARY
        Assert.That(output.WritesOfKnown, Is.EqualTo(3), "the memory of the caller");
#endif
    }

    /// <summary>From inside of the writes before the file, and from that of the file.</summary>
    [Test]
    public void AStreamThatAddsAnImageWhileOneIsWritten()
    {
        PdfWriter? pdf = null;
        var refused = 0;
        var output = new CheckedStream
        {
            OnWrite = () =>
            {
                Assert.That(() => pdf!.AddImage(Photo), Throws.InvalidOperationException);
                refused++;
            },
        };
        pdf = new PdfWriter(output);
        DrawPhotos(pdf);
        pdf.Finish();
        Assert.That(refused, Is.GreaterThan(6));
        Assert.That(output.Written.ToArray(), Is.EqualTo(TestData.Pdf(DrawPhotos)));
    }

    /// <summary>What comes before the file is written then, and the file is not.</summary>
    [Test]
    public void AStreamThatFailsAtAnImageFile()
    {
        var output = new CheckedStream { FailAfter = 1 };
        using var pdf = new PdfWriter(output);
        Assert.That(() => pdf.AddImage(Photo), Throws.InstanceOf<IOException>());
        Assert.That(Encoding.Latin1.GetString(output.Written.ToArray()), Does.EndWith("stream\n"));
        Assert.That(Assert.Throws<InvalidOperationException>(() => pdf.AddImage(Photo))!.InnerException, Is.InstanceOf<IOException>());
        Assert.That(() => pdf.BeginPage(1, 1), Throws.InvalidOperationException);
        Assert.That(pdf.Finish, Throws.InvalidOperationException);
        Assert.That(output.Writes, Is.EqualTo(2));
    }

    [Test]
    public void LeaveOpen()
    {
        foreach (var leaveOpen in new[] { true, false })
        {
            var output = new CheckedStream();

            using (var pdf = new PdfWriter(output, leaveOpen: leaveOpen))
            {
                Draw(pdf);
                pdf.Finish();
                Assert.That(output.IsClosed, Is.False);
            }

            Assert.That(output.IsClosed, Is.EqualTo(!leaveOpen));
        }

        Assert.That(() => new PdfWriter(new MemoryStream([], false)), Throws.ArgumentException);
        Assert.That(() => new PdfWriter((Stream)null!), Throws.ArgumentNullException);
    }

    [Test]
    public void AnIncompleteDocumentCanGoOn()
    {
        using var pdf = new PdfWriter(Stream.Null);
        Assert.That(pdf.Finish, Throws.InvalidOperationException, "no page");
        var page = pdf.BeginPage(1, 1);
        Assert.That(pdf.Finish, Throws.InvalidOperationException, "an open page");
        page.Finish();
        pdf.Finish();
    }

    [Test]
    public void PagesStandInTheOrderOfFinish()
    {
        var pdf = TestData.Pdf(pdf =>
        {
            var pages = Enumerable.Range(0, 4).Select(_ => pdf.BeginPage(300, 200)).ToArray();

            for (var i = 0; i < 4; i++)
                pages[i].DrawText(TestData.Regular, 12, 10, 50, $"{i}", PdfColor.Black);

            foreach (var i in new[] { 2, 0, 3 })
                pages[i].Finish();

            pages[1].Discard();
        });
        Assert.That(Mutool.Pages(pdf), Is.EqualTo(new[] { "2", "0", "3" }));
    }

    /// <summary>The file does not depend on which thread was first.</summary>
    [Test]
    public void PagesRecordedOnManyThreads()
    {
        byte[] Make(bool parallel) => TestData.Pdf(pdf =>
        {
            var images = RandomDrawing.AddImages(pdf);
            var pages = Enumerable.Range(0, 40).Select(_ => pdf.BeginPage(300, 300)).ToArray();
            void Draw(int i) => new RandomDrawing(i, images, () => throw new NotSupportedException()).Draw(pages[i], 30, 3);

            if (parallel)
                Parallel.For(0, 40, new ParallelOptions { MaxDegreeOfParallelism = 8 }, Draw);
            else
                for (var i = 0; i < 40; i++)
                    Draw(i);

            foreach (var page in pages)
                page.Finish();
        });

        var one = Make(false);

        for (var i = 0; i < 10; i++)
            Assert.That(Make(true).AsSpan().SequenceEqual(one));
    }

    [Test]
    public void Metadata()
    {
        var pdf = TestData.Pdf(pdf => Draw(pdf, 1), new PdfWriterOptions
        {
            Title = "Bericht (Überblick) 日本", Author = "A", Subject = "S", Keywords = "k1, k2", Creator = "C", Producer = "P",
            Created = new DateTimeOffset(2024, 2, 29, 13, 5, 6, new TimeSpan(-3, -30, 0)), Modified = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero),
        });
        var plain = Mutool.Plain(pdf);
        Assert.That(plain, Does.Contain("D:20240229130506-03'30'").And.Contain("D:20250102030405"));
        Assert.That(plain, Does.Contain("k1, k2"));
        Assert.That(plain, Does.Contain("Überblick").Or.Contain("FEFF").IgnoreCase.Or.Contain("\u00FE\u00FF"));

        // Nothing that the caller has not said: no time, no name of a machine or user.
        Assert.That(Encoding.Latin1.GetString(Expected), Does.Not.Contain("CreationDate").And.Not.Contain("/Author"));
        Assert.That(TestData.Pdf(pdf => Draw(pdf)), Is.EqualTo(Expected), "the same calls give the same bytes");
    }

    /// <summary>Title and all that can be given until the end: the file is that of a writer that knew it from the start.</summary>
    [Test]
    public async Task InformationThatComesLate([Values] bool pdfA, [Values(1, 4)] int threads)
    {
        PdfWriterOptions Options(string? title) => new()
        {
            PdfA = pdfA, MaxParallelism = threads, Title = title, Author = title is null ? "Nobody" : null, Language = title is null ? "de" : "en",
            Created = title is null ? null : DateTimeOffset.UnixEpoch,
        };

        var known = Options("Known at the end");
        var expected = TestData.Pdf(pdf => Draw(pdf), known);
        Assert.That(TestData.Pdf(pdf =>
        {
            pdf.SetInformation(new PdfWriterOptions { Title = "Not yet" });
            Draw(pdf);
            var options = Options("Known at the end");
            pdf.SetInformation(options);

            // Read by the call. A wrong one changes nothing.
            options.Title = "Too late";
            options.Language = "not a language";
            Assert.That(() => pdf.SetInformation(options), Throws.ArgumentException);
            Assert.That(() => pdf.SetInformation(null!), Throws.ArgumentNullException);
        }, Options(null)), Is.EqualTo(expected));

        var output = new MemoryStream();
        using var pdf = new PdfWriter(output, Options(null));
        Draw(pdf);
        var page = pdf.BeginPage(10, 10);
        Assert.That(pdf.Finish, Throws.InvalidOperationException, "an open page");
        page.Discard();

        // After an attempt to finish, too, and when the pages are out.
        await pdf.FlushAsync();
        pdf.SetInformation(known);
        await pdf.FinishAsync();
        Assert.That(output.ToArray(), Is.EqualTo(expected));
        Assert.That(() => pdf.SetInformation(known), Throws.InvalidOperationException);
        pdf.Dispose();
        Assert.That(() => pdf.SetInformation(known), Throws.InstanceOf<ObjectDisposedException>());
    }

    /// <summary>The file is that of a page which had its size from the start, whatever is on it.</summary>
    [Test]
    public void APageGetsItsSizeAtTheEnd([Values(1, 4)] int threads)
    {
        byte[] Make(bool isLate) => TestData.Pdf(pdf =>
        {
            var images = RandomDrawing.AddImages(pdf);

            for (var i = 0; i < 60; i++)
            {
                var (width, height) = (200 + i, 300 - i);
                var page = isLate ? pdf.BeginPage(1, 1e6f) : pdf.BeginPage(width, height);
                var drawing = new RandomDrawing(i, images, pdf.CreateBlock);
                drawing.Draw(page, 10);

                if (isLate)
                    page.Width = width;

                // In a layer, too.
                page.BeginLayer();

                if (isLate)
                    page.Height = height;

                drawing.Draw(page, 10);
                page.EndLayer();
                page.Finish();
                Assert.That((page.Width, page.Height), Is.EqualTo((width, height)));
                Assert.That(() => page.Height = 5, Throws.InvalidOperationException);
            }
        }, new PdfWriterOptions { MaxParallelism = threads });

        Assert.That(Make(true).AsSpan().SequenceEqual(Make(false)));
    }

    [Test]
    public void ASizeThatAPageCannotHave()
    {
        using var pdf = new PdfWriter(Stream.Null);
        var page = pdf.BeginPage(300, 200);
        Assert.That(() => page.Width = 0, Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That(() => page.Height = -1, Throws.InstanceOf<ArgumentOutOfRangeException>());
        page.Height = 20_000;
        Assert.That((page.Width, page.Height), Is.EqualTo((300, 20_000)));
        page.Discard();
        Assert.That(() => page.Width = 5, Throws.InstanceOf<ObjectDisposedException>());

        using var strict = new PdfWriter(Stream.Null, new PdfWriterOptions { PdfA = true });
        page = strict.BeginPage(300, 200);
        Assert.That(() => page.Width = 2, Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That(() => page.Height = 14_401, Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That((page.Width, page.Height), Is.EqualTo((300, 200)));
    }

    [Test]
    public void WrongOptions()
    {
        Assert.That(() => new PdfWriter(Stream.Null, new PdfWriterOptions { MaxParallelism = 0 }), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => new PdfWriter(Stream.Null, new PdfWriterOptions { MaxWaitingPages = -1 }), Throws.InstanceOf<ArgumentException>());
        Assert.That(TestData.Pdf(pdf => Draw(pdf), new PdfWriterOptions { MaxParallelism = 8 }), Is.EqualTo(Expected));
    }

    [Test]
    public void PdfA()
    {
        var pdf = TestData.Pdf(pdf => Draw(pdf), new PdfWriterOptions { PdfA = true, Title = "T" });
        Assert.That(Mutool.Plain(pdf), Does.Contain("pdfaid"));
        using var strict = new PdfWriter(Stream.Null, new PdfWriterOptions { PdfA = true });
        var page = strict.BeginPage(300, 200);
        var exception = Assert.Throws<PdfException>(() => page.DrawText(TestData.Regular, 12, 0, 0, "a日", PdfColor.Black));
        Assert.That(exception!.Error, Is.EqualTo(PdfError.NotSupported));
        Assert.That(exception.Message, Does.Contain("U+65E5"));
        Assert.That(page.IsEmpty);
        Assert.That(() => strict.BeginPage(2, 100), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => TestData.Page(x => x.DrawText(TestData.Regular, 12, 0, 0, "a日", PdfColor.Black)), Throws.Nothing);
    }

    [Test]
    public void Bookmarks()
    {
        var pdf = TestData.Pdf(pdf =>
        {
            pdf.AddBookmark("Überblick 日本", "one");

            for (var i = 1; i <= 2; i++)
            {
                var page = pdf.BeginPage(300, 200);
                page.AddDestination(i == 1 ? "one" : "two", 10, 20);
                page.Finish();
            }

            Assert.That(() => pdf.AddBookmark("x", "two", 2), Throws.InstanceOf<ArgumentOutOfRangeException>());
            pdf.AddBookmark("Part", "two", 1);
            pdf.AddBookmark("Deeper", "two", 2);
            pdf.AddBookmark("Last", "nowhere");
            Assert.That(() => pdf.AddBookmark("x", "two", -1), Throws.InstanceOf<ArgumentOutOfRangeException>());
            Assert.That(() => pdf.AddBookmark("", "two"), Throws.ArgumentException);
            Assert.That(() => pdf.AddBookmark("x", null!), Throws.ArgumentException);
        }, new PdfWriterOptions { MaxParallelism = 2 });
        var lines = Mutool.Outline(pdf).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.That(lines, Has.Length.EqualTo(4));
        Assert.That(lines.Select(x => System.Text.RegularExpressions.Regex.Match(x, "^.(\\t+)\"(.*)\"").Groups).Select(x => (x[1].Length, x[2].Value)),
            Is.EqualTo(new[] { (1, "Überblick 日本"), (2, "Part"), (3, "Deeper"), (1, "Last") }), string.Join("\n", lines));
        Assert.That(lines.Select(x => x[(x.LastIndexOf('=') + 1)..]), Is.EqualTo(new[] { "one", "two", "two", "nowhere" }));
    }

    [Test]
    public void Language()
    {
        Assert.That(Mutool.Plain(TestData.Pdf(pdf => Draw(pdf, 1), new PdfWriterOptions { Language = "en-GB" })), Does.Contain("/Lang").And.Contain("en-GB"));
        Assert.That(TestData.Pdf(pdf => Draw(pdf), new PdfWriterOptions { Language = "" }), Is.EqualTo(Expected));
        Assert.That(() => new PdfWriter(Stream.Null, new PdfWriterOptions { Language = "en GB" }), Throws.ArgumentException);
    }

    /// <summary>With CLEF_KEEP_FILES, the file can be given to a program that checks PDF/A.</summary>
    [Test]
    public void PdfAWithAllKindsOfContent()
    {
        using var hebrew = TestData.OtherFont("NotoSansHebrew-Regular.ttf");
        using var arabic = TestData.OtherFont("Amiri-Regular.ttf");
        using var japanese = TestData.OtherFont("NotoSansJP-Regular.otf");
        using var variable = TestData.OtherFont("Roboto-Variable.ttf");
        using var bold = variable.CreateInstance([new FontAxisValue("wght", 800)]);
        var pdf = TestData.Pdf(pdf =>
        {
            using var shaper = new TextShaper();
            var photo = pdf.AddImage(TestData.ImageFile("cmyk.jpg"), new PdfImageOptions { MaxPixels = 800 });
            var alpha = pdf.AddImage(TestData.ImageFile("alpha-61x47.webp"));
            var number = pdf.CreateTemplate();
            pdf.AddBookmark("First", "p1");
            pdf.AddBookmark("Part", "p2", 1);
            var flow = new PdfFlow(pdf, new PdfFlowOptions
            {
                OnPageStart = (page, n) => page.AddDestination($"p{n}", 0, 0),
                OnPageEnd = (page, _) => page.DrawTemplate(number, 500, 800),
            });

            foreach (var (font, text) in new[] { (hebrew, "שלום עולם טוב"), (arabic, "الكرامة (world) مُحَمَّد 123 الله"), (japanese, "日本語の文章。PDF"), (bold, "AVATAR Hamburg office 0.5") })
            {
                foreach (var alignment in Enum.GetValues<PdfTextAlignment>())
                    flow.DrawParagraph(shaper, font, 11, string.Join(" ", Enumerable.Repeat(text, 12)), new PdfParagraphStyle(PdfColor.Black) { Alignment = alignment });
            }

            flow.NewPage();
            flow.Page.DrawImageUpright(photo, 50, 50, 100, 80);
            flow.Page.DrawImage(alpha, 200, 50, 100, 80, .5f, PdfBlendMode.Multiply);
            flow.Page.DrawText(ColorGlyphTests.Font, 40, 50, 200, "ABA", PdfColor.FromRgba(0, 0, 200, 100));
            flow.Page.LinkToDestination(new PdfRect(50, 170, 100, 40), "p1");
            flow.Page.BeginLayer(.5f);
            flow.Page.FillPath(new PdfPath().AddEllipse(50, 300, 100, 100), PdfGradient.Radial(new(100, 350), 50, [new(0, PdfColor.White), new(1, PdfColor.Transparent)]));
            flow.Page.EndLayer();
            flow.Finish();
            number.Content.DrawText(TestData.Regular, 9, 0, 0, $"of {pdf.PageCount}", PdfColor.Black);
            number.Finish();
        }, new PdfWriterOptions { PdfA = true, Language = "en", Title = "All", Created = DateTimeOffset.UnixEpoch, MaxParallelism = 3 });
        Assert.That(Mutool.Pages(pdf), Has.Length.GreaterThan(2));
    }

    /// <summary>The body of an answer of a web server.</summary>
    private sealed class OnlyAsynchronous : MemoryStream
    {
        public bool IsDisposedAsynchronously { get; private set; }

        public override void Write(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Synchronous operations are disallowed.");

        public override void Write(ReadOnlySpan<byte> buffer) => throw new InvalidOperationException("Synchronous operations are disallowed.");

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellation)
        {
            base.Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            base.Write(buffer.ToArray(), 0, buffer.Length);
            return default;
        }

        public override ValueTask DisposeAsync()
        {
            IsDisposedAsynchronously = true;
            return base.DisposeAsync();
        }
    }

    [Test]
    public async Task AStreamThatAllowsOnlyAsynchronousWriting()
    {
        using (var pdf = new PdfWriter(new OnlyAsynchronous()))
        {
            var page = pdf.BeginPage(300, 200);
            var exception = Assert.Throws<InvalidOperationException>(page.Finish);
            Assert.That(exception!.Message, Does.Contain("AutoFlush").And.Contain("FinishAsync"));
            Assert.That(exception.InnerException!.Message, Is.EqualTo("Synchronous operations are disallowed."));
        }

        var output = new OnlyAsynchronous();
#if OLD_LIBRARY
        using (var pdf = new PdfWriter(output, new PdfWriterOptions { AutoFlush = false }, leaveOpen: false))
#else
        await using (var pdf = new PdfWriter(output, new PdfWriterOptions { AutoFlush = false }, leaveOpen: false))
#endif
        {
            Draw(pdf);
            await pdf.FinishAsync();
        }

        Assert.That(output.ToArray(), Is.EqualTo(Expected));
#if !OLD_LIBRARY
        Assert.That(output.IsDisposedAsynchronously);
        var open = new OnlyAsynchronous();
        var twice = new PdfWriter(open);
        await twice.DisposeAsync();
        await twice.DisposeAsync();
        Assert.That((open.IsDisposedAsynchronously, open.CanWrite), Is.EqualTo((false, true)));
#endif
    }

    internal sealed class CheckedStream : Stream
    {
        public readonly MemoryStream Written = new();
        public bool Asynchronous;
        public TaskCompletionSource? Gate;
        public int FailAfter = int.MaxValue;
        public bool FailToFlush;
        public Action? OnWrite;
        public ReadOnlyMemory<byte> Last;
        public byte[] Known = [0];

        public int WritesOfKnown { get; private set; }
        public int Writes { get; private set; }
        public int FromArrays { get; private set; }
        public bool IsClosed { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Assert.That(Asynchronous, Is.False, "a synchronous call");
            WritesOfKnown += buffer.Overlaps(Known) ? 1 : 0;
            Take(buffer);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            Last = buffer;
            FromArrays += System.Runtime.InteropServices.MemoryMarshal.TryGetArray(buffer, out _) ? 1 : 0;

            // As a stream does that gives the memory to the system.
            using var pin = buffer.Pin();
            await Task.Yield();

            if (Gate != null)
                await Gate.Task;

            Take(buffer.Span);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellation) => WriteAsync(buffer.AsMemory(offset, count), cancellation).AsTask();

        private void Take(ReadOnlySpan<byte> data)
        {
            if (++Writes > FailAfter)
                throw new IOException("disk full");

            OnWrite?.Invoke();
            Written.Write(data);
        }

        public override void Flush()
        {
            Assert.That(Asynchronous, Is.False, "a synchronous call");

            if (FailToFlush)
                throw new IOException("disk full");
        }

        public override Task FlushAsync(CancellationToken cancellation) => FailToFlush ? Task.FromException(new IOException("disk full")) : Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            IsClosed = true;
            base.Dispose(disposing);
        }
    }
}
