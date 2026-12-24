using System.Numerics;
using System.Runtime.InteropServices;
using Clef.Pdf.Native;

namespace Clef.Pdf.Tests;

/// <summary>
/// Matrices, clips, layers, marks and blocks in any order, against a simple model. Every rectangle must stand in the records with the
/// matrix, clips and layers that were current when it was drawn. All numbers are exact.
/// </summary>
public class StateTests
{
    /// <summary>A clip, layer or mask around a drawing, with the matrix that it was given.</summary>
    private sealed record Item(string Kind, float Id, Matrix3x2 Matrix);

    private sealed record State(Matrix3x2 Matrix, Item[] Around, bool IsLayer = false)
    {
        public State With(string kind, float id = 0) => this with { Around = [.. Around, new Item(kind, id, Matrix)] };
    }

    private sealed record Drawing(float Id, Matrix3x2 Matrix, Item[] Around)
    {
        public Drawing Moved(Matrix3x2 to, Item[] around) => new(Id, Matrix * to, [.. around, .. Around.Select(x => x with { Matrix = x.Matrix * to })]);

        public override string ToString() => $"{Id} {Matrix} {string.Join<Item>(" ", Around)}";
    }

    private sealed class Model
    {
        public readonly Stack<State> Saved = new();
        public State Now = new(Matrix3x2.Identity, []);
        public List<Drawing> Drawn = [];

        public Model Copy()
        {
            var copy = new Model { Now = Now, Drawn = [.. Drawn] };

            foreach (var x in Saved.Reverse())
                copy.Saved.Push(x);

            return copy;
        }
    }

    private static readonly Matrix3x2[] Matrices =
    [
        Matrix3x2.CreateTranslation(8, 0), Matrix3x2.CreateTranslation(-8, 0), Matrix3x2.CreateTranslation(0, 8), Matrix3x2.CreateScale(2), Matrix3x2.CreateScale(.5f), Matrix3x2.Identity,
    ];

    [Test]
    public void EveryRectangleIsWhereItWasDrawn()
    {
        using var pdf = new PdfWriter(Stream.Null);
        var (rollbacks, blocks) = (0, 0);

        for (var seed = 0; seed < 20_000; seed++)
        {
            var random = new Random(seed);
            var page = pdf.BeginPage(300, 300);
            var plain = pdf.BeginPage(300, 300);
            var model = new Model();
            Run(random, [page, plain], model, 25, ref rollbacks, ref blocks, pdf, 0);
            var records = page.Records;
            Assert.That(Read(records).Select(x => $"{x}"), Is.EqualTo(model.Drawn.Select(x => $"{x}")), $"seed {seed}");
            Assert.That(records.AsSpan().SequenceEqual(plain.Records), $"seed {seed}: rolling back has left something");

            // The engine checks the order of the records too.
            if (seed % 10 == 0)
                page.Finish();
            else
                page.Discard();

            plain.Discard();
        }

        Assert.That(Math.Min(rollbacks, blocks), Is.GreaterThan(10_000));
        pdf.Finish();
    }

    /// <summary>The canvases get the same calls, but only the first one also those that are rolled back.</summary>
    private static void Run(Random random, PdfCanvas[] canvases, Model model, int steps, ref int rollbacks, ref int blocks, PdfWriter pdf, int depth)
    {
        for (var i = 0; i < steps; i++)
        {
            switch (random.Next(14))
            {
                case 0 or 1 or 2:
                    var id = random.Next(1, 1_000_000);
                    All(x => x.FillRectangle(0, 0, id, 1, PdfColor.Black));
                    model.Drawn.Add(new Drawing(id, model.Now.Matrix, model.Now.Around));
                    break;
                case 3 or 4 or 5:
                    var matrix = Matrices[random.Next(Matrices.Length)];
                    All(x => x.Transform(matrix));
                    model.Now = model.Now with { Matrix = matrix * model.Now.Matrix };
                    break;
                case 6 or 7:
                    All(x => x.Save());
                    model.Saved.Push(model.Now);
                    model.Now = model.Now with { IsLayer = false };
                    break;
                case 8 or 9 when model.Saved.Count > 0 && !model.Now.IsLayer:
                    All(x => x.Restore());
                    model.Now = model.Saved.Pop();
                    break;
                case 10:
                    var clip = random.Next(1000);
                    All(x => x.ClipRectangle(new PdfRect(0, 0, clip, 1)));
                    model.Now = model.Now.With("clip", clip);
                    break;
                case 11 when depth < 3 && model.Saved.Count < 8:
                    All(x => x.BeginLayer());
                    model.Saved.Push(model.Now);
                    var begin = model.Now;
                    model.Now = begin.With("layer") with { IsLayer = true };
                    Balanced(random, canvases, model, ref rollbacks, ref blocks, pdf, depth + 1);

                    if (random.Next(2) == 0)
                    {
                        All(x => x.BeginMask());
                        model.Now = begin.With("mask") with { IsLayer = true };
                        Balanced(random, canvases, model, ref rollbacks, ref blocks, pdf, depth + 1);
                    }

                    All(x => x.EndLayer());
                    model.Now = model.Saved.Pop();
                    break;
                case 12 when depth < 3:
                    // Everything after the mark goes only to the first canvas and to a copy of the model.
                    var mark = canvases[0].Mark();
                    Run(random, [canvases[0]], model.Copy(), random.Next(12), ref rollbacks, ref blocks, pdf, depth + 1);

                    // A layer that is open is taken back too.
                    if (random.Next(3) == 0)
                    {
                        canvases[0].BeginLayer();
                        canvases[0].Transform(Matrices[random.Next(Matrices.Length)]);
                        canvases[0].FillRectangle(0, 0, 1, 1, PdfColor.Black);

                        if (random.Next(2) == 0)
                            canvases[0].BeginMask();
                    }

                    if (random.Next(2) == 0)
                    {
                        canvases[0].RollBack(mark);
                        Run(random, [canvases[0]], model.Copy(), random.Next(6), ref rollbacks, ref blocks, pdf, depth + 1);
                    }

                    canvases[0].RollBack(mark);
                    rollbacks++;
                    break;
                case 13 when depth < 3:
                    var inside = new Model();
                    var place = Matrices[random.Next(Matrices.Length)];

                    using (var block = pdf.CreateBlock())
                    {
                        // What is saved in the block may stay open.
                        Run(random, [block], inside, random.Next(10), ref rollbacks, ref blocks, pdf, depth + 1);
                        All(x => x.DrawBlock(block, place));
                    }

                    var to = place * model.Now.Matrix;
                    model.Drawn.AddRange(inside.Drawn.Select(x => x.Moved(to, model.Now.Around)));
                    blocks++;
                    break;
            }
        }

        void All(Action<PdfCanvas> action)
        {
            foreach (var x in canvases)
                action(x);
        }
    }

    /// <summary>Saves that are left open are closed by the end of the layer.</summary>
    private static void Balanced(Random random, PdfCanvas[] canvases, Model model, ref int rollbacks, ref int blocks, PdfWriter pdf, int depth)
    {
        var saved = model.Saved.Count;
        Run(random, canvases, model, random.Next(8), ref rollbacks, ref blocks, pdf, depth);

        while (model.Saved.Count > saved)
            model.Now = model.Saved.Pop();
    }

    private static List<Drawing> Read(byte[] records)
    {
        var drawn = new List<Drawing>();
        var saved = new Stack<State>();
        var now = new State(Matrix3x2.Identity, []);

        for (var at = 0; at < records.Length;)
        {
            var op = (Op)BitConverter.ToUInt32(records, at);
            var body = records.AsSpan(at + 8, BitConverter.ToInt32(records, at + 4));
            at += 8 + body.Length;

            switch (op)
            {
                case Op.Matrix:
                    var next = MemoryMarshal.Read<Matrix3x2>(body);
                    Assert.That(next, Is.Not.EqualTo(now.Matrix), "a matrix that changes nothing");
                    now = now with { Matrix = next };
                    break;
                case Op.Rectangle:
                    drawn.Add(new Drawing(MemoryMarshal.Cast<byte, float>(body)[2], now.Matrix, now.Around));
                    break;
                case Op.Save:
                    saved.Push(now);
                    break;
                case Op.Clip:
                    now = now.With("clip", MemoryMarshal.Cast<byte, float>(body)[7]);
                    break;
                case Op.Layer:
                    saved.Push(now);
                    now = now.With("layer");
                    break;
                case Op.LayerMask:
                    now = saved.Peek().With("mask");
                    break;
                case Op.Restore or Op.LayerEnd:
                    now = saved.Pop();
                    break;
                default:
                    Assert.Fail($"{op}");
                    break;
            }
        }

        return drawn;
    }

    /// <summary>The matrix is replaced, and the clip stays, also in a layer under a matrix that cannot be inverted.</summary>
    [Test]
    public void TheMatrixCanBeSet()
    {
        var picture = Mutool.Draw(TestData.Page(page =>
        {
            page.ClipRectangle(new PdfRect(0, 0, 100, 100));
            page.Transform(Matrix3x2.CreateScale(0, 1));
            page.BeginLayer();
            page.CurrentTransform = Matrix3x2.CreateTranslation(20, 20);
            Assert.That(page.CurrentTransform, Is.EqualTo(Matrix3x2.CreateTranslation(20, 20)));
            page.FillRectangle(0, 0, 200, 50, PdfColor.Black);
            page.EndLayer();
            Assert.That(page.CurrentTransform, Is.EqualTo(Matrix3x2.CreateScale(0, 1)));
            Assert.That(() => page.CurrentTransform = new Matrix3x2(float.NaN, 0, 0, 1, 0, 0), Throws.ArgumentException);
        }))[0];
        Assert.That((picture[19, 40].R, picture[21, 40].R, picture[98, 40].R, picture[101, 40].R, picture[50, 71].R), Is.EqualTo(((byte)255, (byte)0, (byte)0, (byte)255, (byte)255)));
    }
}
