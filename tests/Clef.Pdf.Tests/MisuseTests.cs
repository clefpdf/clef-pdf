using System.Diagnostics;
using System.Numerics;
using Clef.Pdf.Native;

namespace Clef.Pdf.Tests;

/// <summary>Wrong use gives an exception, never a damaged file or memory.</summary>
public class MisuseTests
{
    private static readonly PdfFont Font = TestData.Regular;

    /// <summary>One call of every drawing method.</summary>
    private static IEnumerable<(string Name, Action<PdfCanvas> Call)> Calls(PdfImage image, PdfBlock block)
    {
        var path = new PdfPath().AddRectangle(0, 0, 5, 5);
        yield return ("Save", c => c.Save());
        yield return ("Restore", c => { c.Save(); c.Restore(); });
        yield return ("RestoreTo", c => c.RestoreTo(0));
        yield return ("Transform", c => c.Transform(Matrix3x2.Identity));
        yield return ("Translate", c => c.Translate(1, 1));
        yield return ("CurrentTransform", c => _ = c.CurrentTransform);
        yield return ("IsEmpty", c => _ = c.IsEmpty);
        yield return ("ClipRectangle", c => c.ClipRectangle(new PdfRect(0, 0, 100, 100)));
        yield return ("ClipPath", c => c.ClipPath(path));
        yield return ("FillRectangle", c => c.FillRectangle(0, 0, 1, 1, PdfColor.Black));
        yield return ("FillPath", c => c.FillPath(path, PdfColor.Black));
        yield return ("StrokePath", c => c.StrokePath(path, new PdfStroke(PdfColor.Black, 1)));
        yield return ("DrawPath", c => c.DrawPath(path, PdfColor.Black, new PdfStroke(PdfColor.White, 1)));
        yield return ("DrawLine", c => c.DrawLine(0, 0, 1, 1, new PdfStroke(PdfColor.Black, 1)));
        yield return ("DrawText", c => c.DrawText(Font, 10, 0, 0, "x", PdfColor.Black));
        yield return ("DrawGlyphs", c => c.DrawGlyphs(Font, 10, 0, 0, [new PdfGlyph(5, 0, 0, 0)], "x", PdfColor.Black));
        yield return ("AddGlyphs", c => c.AddGlyphs(Font, 10, 0, 0, 1, "x", PdfColor.Black));
        yield return ("DrawImage", c => c.DrawImage(image, 0, 0, 1, 1));
        yield return ("DrawBlock", c => c.DrawBlock(block, 0, 0));
        yield return ("InsertBlock", c => c.InsertBlock(c.Mark(), block, 0, 0));
        yield return ("BeginLayer", c => { c.BeginLayer(); c.EndLayer(); });
        yield return ("LinkToUri", c => c.LinkToUri(new PdfRect(0, 0, 1, 1), "https://example.com"));
        yield return ("LinkToDestination", c => c.LinkToDestination(new PdfRect(0, 0, 1, 1), "x"));
        yield return ("AddDestination", c => c.AddDestination("x", 0, 0));
        yield return ("Mark", c => c.RollBack(c.Mark()));
    }

    [Test]
    public void NothingWorksAfterTheEnd()
    {
        using var pdf = new PdfWriter(Stream.Null);
        var image = pdf.AddImage([0, 0, 0, 255], 1, 1);
        using var block = pdf.CreateBlock();
        var calls = Calls(image, block).ToArray();
        var finished = pdf.BeginPage(100, 100);
        var discarded = pdf.BeginPage(100, 100);
        var disposed = pdf.CreateBlock();
        var open = pdf.CreateBlock();

        foreach (var (name, call) in calls)
            Assert.That(() => call(finished), Throws.Nothing, name);

        finished.Finish();
        discarded.Discard();
        disposed.Dispose();

        foreach (var (name, call) in calls)
        {
            // An ObjectDisposedException is one too.
            Assert.That(() => call(finished), Throws.InvalidOperationException, name);
            Assert.That(() => call(discarded), Throws.InstanceOf<ObjectDisposedException>(), name);
            Assert.That(() => call(disposed), Throws.InstanceOf<ObjectDisposedException>(), name);
        }

        Assert.That(finished.Finish, Throws.InvalidOperationException);
        Assert.That(finished.Discard, Throws.Nothing);
        Assert.That(discarded.Finish, Throws.InstanceOf<ObjectDisposedException>());
        Assert.That(disposed.Dispose, Throws.Nothing);

        // The memory of the finished page serves this one, and the old object cannot reach it.
        var next = pdf.BeginPage(100, 100);
        Assert.That(() => finished.FillRectangle(0, 0, 1, 1, PdfColor.Black), Throws.InvalidOperationException);
        Assert.That(next.IsEmpty);
        next.Finish();
        pdf.Finish();

        foreach (var (name, call) in calls)
            Assert.That(() => call(open), Throws.InstanceOf<ObjectDisposedException>(), name);

        Assert.That(() => pdf.BeginPage(100, 100), Throws.InvalidOperationException);
        Assert.That(() => pdf.CreateBlock(), Throws.InvalidOperationException);
        Assert.That(() => pdf.AddImage([0, 0, 0, 255], 1, 1), Throws.InvalidOperationException);
        Assert.That(pdf.Finish, Throws.InvalidOperationException);
        Assert.That(pdf.Flush, Throws.InvalidOperationException);
        pdf.Dispose();
        pdf.Dispose();
        Assert.That(() => pdf.BeginPage(100, 100), Throws.InstanceOf<ObjectDisposedException>());
    }

    [Test]
    public void PartsOfAnotherDocumentAreRefused()
    {
        using var pdf = new PdfWriter(Stream.Null);
        using var other = new PdfWriter(Stream.Null);
        using var renderer = new PageRenderer();
        var page = pdf.BeginPage(100, 100);
        Assert.That(() => page.DrawImage(other.AddImage([0, 0, 0, 255], 1, 1), 0, 0, 1, 1), Throws.ArgumentException);
        Assert.That(() => page.DrawImage(renderer.AddImage([0, 0, 0, 255], 1, 1), 0, 0, 1, 1), Throws.ArgumentException);
        Assert.That(() => page.DrawBlock(other.CreateBlock(), 0, 0), Throws.ArgumentException);
        Assert.That(() => page.InsertBlock(page.Mark(), other.CreateBlock(), 0, 0), Throws.ArgumentException);
        Assert.That(() => renderer.RenderPng(page, new MemoryStream(), 1), Throws.ArgumentException);
        var block = pdf.CreateBlock();
        Assert.That(() => block.DrawBlock(block, 0, 0), Throws.ArgumentException);
        Assert.That(() => block.InsertBlock(block.Mark(), block, 0, 0), Throws.ArgumentException);
        Assert.That(page.IsEmpty);
    }

    [Test]
    public void NumbersThatAreNoneAreRefused([Values(float.NaN, float.PositiveInfinity, float.NegativeInfinity)] float bad)
    {
        using var pdf = new PdfWriter(Stream.Null);
        var image = pdf.AddImage([0, 0, 0, 255], 1, 1);
        using var block = pdf.CreateBlock();
        var page = pdf.BeginPage(100, 100);
        var path = new PdfPath();
        var calls = new Action[]
        {
            () => page.Translate(bad, 0),
            () => page.Transform(new Matrix3x2(1, bad, 0, 1, 0, 0)),
            () => page.ClipRectangle(new PdfRect(0, 0, bad, 1)),
            () => page.FillRectangle(bad, 0, 1, 1, PdfColor.Black),
            () => page.FillRectangle(0, 0, 1, bad, PdfColor.Black),
            () => page.DrawLine(0, bad, 0, 0, new PdfStroke(PdfColor.Black, 1)),
            () => page.DrawLine(0, 0, 0, 0, new PdfStroke(PdfColor.Black, bad)),
            () => page.DrawText(Font, bad, 0, 0, "x", PdfColor.Black),
            () => page.DrawText(Font, 10, bad, 0, "x", PdfColor.Black),
            () => page.DrawGlyphs(Font, 10, 0, 0, [new PdfGlyph(5, bad, 0, 0)], "x", PdfColor.Black),
            () => page.DrawGlyphs(Font, 10, 0, 0, [new PdfGlyph(5, 0, 0, 0)], "x", new PdfTextStyle(PdfColor.Black) { Skew = bad }),
            () => page.DrawImage(image, 0, 0, bad, 1),
            () => page.DrawImage(image, 0, 0, 1, 1, float.IsNaN(bad) ? bad : -1),
            () => page.DrawBlock(block, bad, 0),
            () => page.InsertBlock(page.Mark(), block, 0, bad),
            () => page.BeginLayer(1, PdfBlendMode.Normal, new PdfRect(bad, 0, 0, 0)),
            () => page.LinkToUri(new PdfRect(bad, 0, 0, 0), "x"),
            () => page.AddDestination("x", 0, bad),
            () => path.MoveTo(bad, 0),
            () => path.AddEllipse(0, 0, bad, 1),
            () => PdfGradient.Linear(new Vector2(bad, 0), default, PdfColor.Black, PdfColor.White),
            () => PdfGradient.Linear(default, Vector2.One, [new(0, PdfColor.Black), new(bad, PdfColor.Black)]),
            () => pdf.BeginPage(bad, 100),
            () => pdf.BeginPage(100, bad),
            () => page.Width = bad,
            () => page.Height = bad,
        };

        for (var i = 0; i < calls.Length; i++)
            Assert.That(() => calls[i](), Throws.InstanceOf<ArgumentException>(), $"{i}");

        Assert.That(page.IsEmpty);
    }

    /// <summary>Matrices that are finite but whose product is not.</summary>
    [Test]
    public void OverflowIsRefused()
    {
        using var pdf = new PdfWriter(Stream.Null);
        var page = pdf.BeginPage(100, 100);
        page.Transform(Matrix3x2.CreateScale(1e30f));
        Assert.That(() => page.Transform(Matrix3x2.CreateScale(1e30f)), Throws.InstanceOf<ArgumentException>());
        using var block = pdf.CreateBlock();
        block.Transform(Matrix3x2.CreateScale(1e30f));
        block.FillRectangle(0, 0, 1, 1, PdfColor.Black);
        var before = page.Records;
        Assert.That(() => page.DrawBlock(block, 0, 0), Throws.InstanceOf<ArgumentException>());
        Assert.That(page.Records, Is.EqualTo(before));
    }

    [Test]
    public void OtherWrongArguments()
    {
        using var pdf = new PdfWriter(Stream.Null);
        var page = pdf.BeginPage(100, 100);
        var path = new PdfPath().AddRectangle(0, 0, 1, 1);
        using var shaper = new TextShaper();

        Assert.That(() => page.DrawText(null!, 10, 0, 0, "x", PdfColor.Black), Throws.ArgumentNullException);
        Assert.That(() => page.DrawText(Font, 0, 0, 0, "x", PdfColor.Black), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => page.DrawText(Font, -1, 0, 0, "x", PdfColor.Black), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => page.DrawImage(null!, 0, 0, 1, 1), Throws.ArgumentNullException);
        Assert.That(() => page.FillPath(null!, PdfColor.Black), Throws.ArgumentNullException);
        Assert.That(() => page.FillPath(path, PdfColor.Black, (PdfFillRule)9), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => page.BeginLayer(1, (PdfBlendMode)99), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => page.BeginLayer(1.5f), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => page.StrokePath(path, new PdfStroke(PdfColor.Black, 1) { Dashes = new float[] { -1, 1 } }), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => page.StrokePath(path, new PdfStroke(PdfColor.Black, 1) { Dashes = new float[] { 0, 0 } }), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => page.LinkToUri(default, ""), Throws.ArgumentException);
        Assert.That(() => page.DrawGlyphs(Font, 10, 0, 0, [new PdfGlyph(100_000, 0, 0, 0)], "x", PdfColor.Black), Throws.ArgumentException, "no such glyph");
        Assert.That(() => page.DrawGlyphs(Font, 10, 0, 0, [new PdfGlyph(5, 0, 0, 1)], "x", PdfColor.Black), Throws.ArgumentException, "cluster after the text");
        Assert.That(() => page.DrawGlyphs(Font, 10, 0, 0, [new PdfGlyph(5, 0, 0, -1)], "x", PdfColor.Black), Throws.ArgumentException);
        Assert.That(() => page.DrawGlyphs(Font, 10, 0, 0, [new PdfGlyph(5, 0, 0, 1), new PdfGlyph(5, 0, 0, 0)], "xy", PdfColor.Black), Throws.ArgumentException, "falling");
        Assert.That(() => page.DrawGlyphs(shaper.Shape(Font, "abc"), 2, 1, 10, 0, 0, PdfColor.Black), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => page.DrawGlyphs(shaper.Shape(Font, "abc"), 0, 4, 10, 0, 0, PdfColor.Black), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => page.DrawGlyphs(default(ShapedText), 0, 0, 10, 0, 0, PdfColor.Black), Throws.InstanceOf<Exception>());
        Assert.That(() => page.EndLayer(), Throws.InvalidOperationException);
        Assert.That(() => page.BeginMask(), Throws.InvalidOperationException);
        Assert.That(() => page.RestoreTo(-1), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => pdf.BeginPage(0, 10), Throws.InstanceOf<ArgumentException>());
        Assert.That(page.IsEmpty);

        page.BeginLayer();
        Assert.That(page.Restore, Throws.InvalidOperationException);
        Assert.That(() => page.RestoreTo(0), Throws.InvalidOperationException);
        Assert.That(page.Finish, Throws.InvalidOperationException, "an open layer");
        page.EndLayer();
        page.Finish();
        Assert.That(pdf.PageCount, Is.EqualTo(1));
    }

    [Test]
    public void DeepNestingIsRefusedAndTheRestGoesOn()
    {
        using var pdf = new PdfWriter(Stream.Null);
        var page = pdf.BeginPage(100, 100);
        var depth = 0;

        Assert.That(() =>
        {
            for (; depth < 1000; depth++)
                page.BeginLayer();
        }, Throws.InvalidOperationException);
        Assert.That(depth, Is.EqualTo(64));
        using var block = pdf.CreateBlock();
        block.BeginLayer();
        block.EndLayer();
        Assert.That(() => page.DrawBlock(block, 0, 0), Throws.InvalidOperationException, "too deep with the block");
        page.EndLayer();
        page.DrawBlock(block, 0, 0);

        for (var i = 0; i < 100_000; i++)
            page.Save();

        for (var i = 1; i < depth; i++)
            page.EndLayer();

        page.Finish();
        pdf.Finish();
    }

    // ---- Text that is out of date ----

    [Test]
    public void AShapedTextEndsWithTheNextOne()
    {
        using var pdf = new PdfWriter(Stream.Null);
        var page = pdf.BeginPage(100, 100);
        var shaper = new TextShaper();
        var first = shaper.Shape(Font, "first");
        var second = shaper.Shape(Font, "second");
        page.DrawGlyphs(second, 0, second.Count, 10, 0, 0, PdfColor.Black);
        Refused(first);
        shaper.Dispose();
        Refused(second);
        Assert.That(() => shaper.Shape(Font, "x"), Throws.InstanceOf<ObjectDisposedException>());

        void Refused(ShapedText text)
        {
            var count = 0;

            for (var i = 0; i < 4; i++)
            {
                try
                {
                    _ = i switch
                    {
                        0 => text.GetWidth(10), 1 => text.FitLine(0, 10, 10).Width, 2 => text.Glyphs.Length, _ => Draw(text),
                    };
                }
                catch (InvalidOperationException)
                {
                    count++;
                }
            }

            Assert.That(count, Is.EqualTo(4));
        }

        float Draw(ShapedText text)
        {
            page.DrawGlyphs(text, 0, text.Count, 10, 0, 0, PdfColor.Black);
            return 0;
        }
    }

    // ---- AddGlyphs ----

    [Test]
    public void GlyphsAreTakenByTheNextCall()
    {
        var direct = TestData.Page(page =>
        {
            page.DrawGlyphs(Font, 20, 10, 50, [new(Font.GetGlyph('a'), 0, 0, 0), new(Font.GetGlyph('b'), 15, 0, 1)], "ab", PdfColor.Black);
            page.FillRectangle(0, 0, 5, 5, PdfColor.Black);
        });
        var added = TestData.Page(page =>
        {
            var glyphs = page.AddGlyphs(Font, 20, 10, 50, 2, "ab", PdfColor.Black);
            glyphs[0] = new(Font.GetGlyph('a'), 0, 0, 0);
            glyphs[1] = new(Font.GetGlyph('b'), 15, 0, 1);
            page.FillRectangle(0, 0, 5, 5, PdfColor.Black);

            // Too late, and without effect.
            glyphs[0] = new(uint.MaxValue, float.NaN, 0, -5);
        });
        Assert.That(added, Is.EqualTo(direct));
        Assert.That(TestData.Page(page => page.AddGlyphs(Font, 20, 10, 50, 1, "a", PdfColor.Black)[0] = new(Font.GetGlyph('a'), 0, 0, 0)), Has.Length.GreaterThan(1000), "taken by Finish");
    }

    [Test]
    public void BadGlyphsAreRefusedByTheNextCall()
    {
        using var pdf = new PdfWriter(Stream.Null);
        var page = pdf.BeginPage(100, 100);
        page.FillRectangle(0, 0, 1, 1, PdfColor.Black);
        var before = page.Records;
        page.AddGlyphs(Font, 20, 10, 50, 2, "ab", PdfColor.Black)[1] = new(1_000_000, 0, 0, 1);
        Assert.That(() => page.FillRectangle(0, 0, 5, 5, PdfColor.Black), Throws.ArgumentException);
        Assert.That(page.Records, Is.EqualTo(before));
        page.FillRectangle(0, 0, 5, 5, PdfColor.Black);
        page.AddGlyphs(Font, 20, 10, 50, 2, "ab", PdfColor.Black)[1] = new(1, float.NaN, 0, 1);
        Assert.That(page.Finish, Throws.ArgumentException);
        page.Finish();
        pdf.Finish();
    }

    /// <summary>The span stays harmless memory when the recording moves, is finished, and serves another page.</summary>
    [Test]
    public void TheSpanOfGlyphsOutlivesEverything()
    {
        var pdf = new PdfWriter(Stream.Null);
        var page = pdf.BeginPage(100, 100);
        var glyphs = page.AddGlyphs(Font, 20, 10, 50, 1000, "ab", PdfColor.Black);

        for (var i = 0; i < 100_000; i++)
            page.FillRectangle(i, 0, 1, 1, PdfColor.Black);

        glyphs.Fill(new PdfGlyph(uint.MaxValue, float.NaN, float.NaN, -1));
        page.Finish();
        glyphs.Fill(new PdfGlyph(uint.MaxValue, float.NaN, float.NaN, -1));
        var next = pdf.BeginPage(100, 100);
        next.DrawText(Font, 12, 0, 0, "next", PdfColor.Black);
        glyphs.Fill(new PdfGlyph(uint.MaxValue, float.NaN, float.NaN, -1));
        next.Finish();
        pdf.Finish();
        pdf.Dispose();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        glyphs.Fill(new PdfGlyph(uint.MaxValue, float.NaN, float.NaN, -1));
        Assert.That(glyphs[999].Cluster, Is.EqualTo(-1));
    }

    // ---- Threads ----

    /// <summary>On threads of their own that begin together, so that their calls meet.</summary>
    private static void OnFourThreads(Action action)
    {
        using var start = new Barrier(4);
        Task.WaitAll(Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            action();
        }, TaskCreationOptions.LongRunning)).ToArray());
    }

    /// <summary>Each call works or throws, and the document stays correct.</summary>
    [Test]
    public void TwoThreadsOnOnePage()
    {
        var output = new MemoryStream();
        using var pdf = new PdfWriter(output);
        var image = pdf.AddImage([0, 0, 0, 255], 1, 1);
        using var block = pdf.CreateBlock();
        block.FillRectangle(0, 0, 1, 1, PdfColor.Black);
        var (refused, pages) = (0, 0);
        var time = Stopwatch.StartNew();

        // More than 40 only while no calls have met, which can happen on a busy computer.
        for (; pages < 40 || (refused == 0 && time.Elapsed.TotalMinutes < 1); pages++)
        {
            var page = pdf.BeginPage(100, 100);

            // Without layers and rolling back, which the threads would take from each other.
            var calls = Calls(image, block).Where(x => x.Name is not ("BeginLayer" or "Mark" or "AddGlyphs" or "Restore")).ToArray();
            OnFourThreads(() =>
            {
                for (var i = 0; i < 2000; i++)
                {
                    try
                    {
                        calls[i % calls.Length].Call(page);
                    }
                    catch (InvalidOperationException)
                    {
                        Interlocked.Increment(ref refused);
                    }
                }
            });
            page.Finish();
        }

        pdf.Finish();
        TestContext.WriteLine($"{refused} calls refused");
        Assert.That(refused, Is.GreaterThan(0));
        Assert.That(Mutool.Draw(output.ToArray()), Has.Length.EqualTo(pages));
    }

    [Test]
    public void TwoThreadsOnOneWriterAndShaper()
    {
        using var pdf = new PdfWriter(Stream.Null);
        using var shaper = new TextShaper();
        var (refused, finished) = (0, 0);
        var time = Stopwatch.StartNew();

        do
        {
            OnFourThreads(() =>
            {
                for (var i = 0; i < 3000; i++)
                {
                    PdfPage? page = null;

                    try
                    {
                        page = pdf.BeginPage(100, 100);
                        var text = shaper.Shape(Font, "some text");
                        page.DrawGlyphs(text, 0, text.Count, 10, 0, 10, PdfColor.Black);
                        page.Finish();
                        Interlocked.Increment(ref finished);
                    }
                    catch (InvalidOperationException)
                    {
                        Interlocked.Increment(ref refused);
                        page?.Discard();
                    }
                }
            });
        }
        while (refused == 0 && time.Elapsed.TotalMinutes < 1);

        TestContext.WriteLine($"{refused} calls refused, {finished} pages");
        Assert.That(pdf.PageCount, Is.EqualTo(finished));
        Assert.That(refused, Is.GreaterThan(0));
        pdf.Finish();
    }

    [Test]
    public void DisposeWhileOthersDraw()
    {
        for (var round = 0; round < 200; round++)
        {
            var pdf = new PdfWriter(Stream.Null);
            var pages = Enumerable.Range(0, 3).Select(_ => pdf.BeginPage(100, 100)).ToArray();
            using var start = new Barrier(4);
            var threads = pages.Select(page => new Thread(() =>
            {
                start.SignalAndWait();

                try
                {
                    for (var i = 0; i < 100_000; i++)
                        page.DrawText(Font, 10, 0, 0, "text while it is disposed", PdfColor.Black);
                }
                catch (ObjectDisposedException)
                {
                }
            })).ToArray();

            foreach (var x in threads)
                x.Start();

            start.SignalAndWait();
            pdf.Dispose();

            foreach (var x in threads)
                x.Join();
        }
    }

    /// <summary>A shaper gives the library nothing but the number of the font.</summary>
    [Test]
    public void AFontIsDisposedWhileOthersShape()
    {
        var file = TestData.FontFile("Lato-Regular.ttf");

        for (var round = 0; round < 200; round++)
        {
            var font = PdfFont.Open(file);
            using var start = new Barrier(4);
            var threads = Enumerable.Range(0, 3).Select(_ => Task.Factory.StartNew(() =>
            {
                using var shaper = new TextShaper();
                start.SignalAndWait();
                Assert.That(() =>
                {
                    while (shaper.Shape(font, "Hamburg").Count == 7)
                    {
                    }
                }, Throws.InstanceOf<ObjectDisposedException>());
            }, TaskCreationOptions.LongRunning)).ToArray();
            start.SignalAndWait();
            font.Dispose();
            Task.WaitAll(threads);
        }
    }

    [Test]
    public unsafe void TheNumberOfADisposedFontIsRefused()
    {
        var font = TestData.Font("Lato-Regular.ttf");
        var number = font.Face.Number;
        using var buffer = BufferHandle.Create();
        var options = new ShapeOptions { Size = (uint)sizeof(ShapeOptions) };
        Assert.That((Status)NativeMethods.clefw_shape_text(number, buffer, null, 0, options, out _), Is.EqualTo(Status.Ok));
        font.Dispose();
        Assert.That(() => NativeError.Check(NativeMethods.clefw_shape_text(number, buffer, null, 0, options, out _)), Throws.InstanceOf<ObjectDisposedException>(), "although the buffer still holds it");
        Assert.That(() => NativeError.Check(NativeMethods.clefw_shape_text(buffer.Number, buffer, null, 0, options, out _)), Throws.InstanceOf<ObjectDisposedException>());
    }

    /// <summary>Whoever forgets Dispose loses memory only until the garbage collector comes.</summary>
    [Test]
    public void ForgottenDocumentsAreCollected()
    {
        static WeakReference Make()
        {
            var pdf = new PdfWriter(Stream.Null);
            var page = pdf.BeginPage(100, 100);
            page.DrawText(Font, 10, 0, 0, "x", PdfColor.Black);
            page.Finish();
            pdf.BeginPage(100, 100);
            return new WeakReference(pdf);
        }

        var all = Enumerable.Range(0, 50).Select(_ => Make()).ToArray();

        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.That(all.Count(x => x.IsAlive), Is.LessThan(3));
    }

    [Test]
    public void AFontThatIsDisposedStaysInDocumentsThatUseIt()
    {
        var font = TestData.Font("Lato-Regular.ttf");
        var pdf = TestData.Pdf(pdf =>
        {
            var page = pdf.BeginPage(300, 200);
            page.DrawText(font, 12, 10, 50, "still here", PdfColor.Black);
            font.Dispose();
            page.Finish();
        });
        Assert.That(Mutool.Text(pdf), Is.EqualTo("still here"));
        Assert.That(() => font.GetGlyph('a'), Throws.InstanceOf<ObjectDisposedException>());
        Assert.That(() => TestData.Page(page => page.DrawText(font, 12, 0, 0, "x", PdfColor.Black)), Throws.InstanceOf<ObjectDisposedException>());
        Assert.That(font.FamilyName, Is.EqualTo("Lato"));
    }

    /// <summary>The same rules hold for the content of a template.</summary>
    [Test]
    public void NothingWorksOnATemplateThatIsFilled()
    {
        using var pdf = new PdfWriter(Stream.Null);
        var image = pdf.AddImage([0, 0, 0, 255], 1, 1);
        using var block = pdf.CreateBlock();
        var shown = pdf.CreateTemplate();
        var (filled, open) = (pdf.CreateTemplate(), pdf.CreateTemplate());
        var calls = Calls(image, block).Append(("DrawTemplate", c => c.DrawTemplate(shown, 0, 0))).ToArray();
        string[] refused = ["LinkToUri", "LinkToDestination", "AddDestination"];

        foreach (var (name, call) in calls)
            Assert.That(() => call(filled.Content), refused.Contains(name) ? Throws.InvalidOperationException : Throws.Nothing, name);

        filled.Finish();

        foreach (var (name, call) in calls)
            Assert.That(() => call(filled.Content), Throws.InvalidOperationException, name);

        Assert.That(filled.Finish, Throws.InvalidOperationException);
        Assert.That(() => filled.Finish(block), Throws.InvalidOperationException);
        Assert.That(() => open.Finish(null!), Throws.ArgumentNullException);

        // Parts of another document, a page as well as a template.
        using var other = new PdfWriter(Stream.Null);
        using var foreign = other.CreateBlock();
        Assert.That(() => open.Finish(foreign), Throws.ArgumentException);
        var page = pdf.BeginPage(10, 10);
        Assert.That(() => page.DrawTemplate(other.CreateTemplate(), 0, 0), Throws.ArgumentException);
        page.Discard();
        Assert.That(() => open.Content.DrawTemplate(open, 0, 0), Throws.ArgumentException, "itself");
        open.Finish();
        Assert.That(pdf.Finish, Throws.InvalidOperationException, "there is no page");
        pdf.BeginPage(10, 10).Finish();
        Assert.That(pdf.Finish, Throws.InvalidOperationException, "one that is filled shows one that is not");
        shown.Finish();
        pdf.Finish();
        Assert.That(() => pdf.CreateTemplate(), Throws.InvalidOperationException);
    }
}
