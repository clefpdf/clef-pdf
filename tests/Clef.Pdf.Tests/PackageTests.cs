using System.IO.Compression;
using System.Text;
using CheckedStream = Clef.Pdf.Tests.OutputTests.CheckedStream;

namespace Clef.Pdf.Tests;

public class PackageTests
{
    private static readonly byte[] Photo = TestData.ImageFile("size-130x9.jpg");
    private static readonly string Text = string.Concat(Enumerable.Repeat("<a>äöü 漢字 😀</a>\n", 5000));

    private static void Write(PackageWriter package)
    {
        package.AddPart("[Content_Types].xml", Text);
        package.AddPart("images/größe.jpg", Photo, compress: false);
        package.AddPart("zeros.bin", new byte[100_000]);
        package.AddPart("empty.txt", "");
        package.AddPart("empty.bin", [], compress: false);
        package.AddPart("half.txt", "a\ud83db");
        package.Finish();
    }

    [Test]
    public void OtherProgramsCanReadIt()
    {
        var output = new CheckedStream { Known = Photo };

        using (var package = new PackageWriter(output))
            Write(package);

        Assert.That(output.IsClosed, Is.False);
#if !OLD_LIBRARY
        Assert.That(output.WritesOfKnown, Is.EqualTo(1), "the memory of the caller");
#endif
        using var zip = new ZipArchive(new MemoryStream(output.Written.ToArray()));
        Assert.That(zip.Entries.Select(x => x.FullName), Is.EqualTo(new[] { "[Content_Types].xml", "images/größe.jpg", "zeros.bin", "empty.txt", "empty.bin", "half.txt" }));
        Assert.That(zip.Entries.Select(Read), Is.EqualTo(new[] { Encoding.UTF8.GetBytes(Text), Photo, new byte[100_000], [], [], "a\ufffdb"u8.ToArray() }));
        Assert.That(zip.Entries[0].CompressedLength, Is.LessThan(5000));
        Assert.That(zip.Entries[1].CompressedLength, Is.EqualTo(Photo.Length));
        Assert.That(zip.Entries.Select(x => x.LastWriteTime.DateTime), Is.All.EqualTo(new DateTime(1980, 1, 1)));

        var again = new MemoryStream();
        using (var package = new PackageWriter(again))
            Write(package);

        Assert.That(again.ToArray(), Is.EqualTo(output.Written.ToArray()));

        static byte[] Read(ZipArchiveEntry entry)
        {
            using var stream = entry.Open();
            var content = new MemoryStream();
            stream.CopyTo(content);
            return content.ToArray();
        }
    }

    /// <summary>From inside of the output of the library, and from that of the caller's memory.</summary>
    [Test]
    public void AStreamThatCallsTheWriter()
    {
        PackageWriter? package = null;
        var refused = 0;
        var output = new CheckedStream
        {
            OnWrite = () =>
            {
                Assert.That(() => package!.AddPart("b", Photo), Throws.InvalidOperationException);
                Assert.That(package!.Finish, Throws.InvalidOperationException);
                refused++;
            },
        };

        using (package = new PackageWriter(output))
            Write(package);

        Assert.That(refused, Is.GreaterThanOrEqualTo(8));
        var expected = new MemoryStream();

        using (package = new PackageWriter(expected))
            Write(package);

        Assert.That(output.Written.ToArray(), Is.EqualTo(expected.ToArray()));
    }

    [Test]
    public void ASecondThreadIsRefused()
    {
        using ManualResetEventSlim writing = new(), refused = new();
        var output = new CheckedStream
        {
            OnWrite = () =>
            {
                writing.Set();
                refused.Wait();
            },
        };
        using var package = new PackageWriter(output);
        var first = Task.Run(() => package.AddPart("a", Text));
        writing.Wait();
        Assert.That(() => package.AddPart("b", Text), Throws.InvalidOperationException);
        refused.Set();
        first.Wait();
        package.AddPart("b", Text);
        package.Finish();
        Assert.That(new ZipArchive(new MemoryStream(output.Written.ToArray())).Entries, Has.Count.EqualTo(2));
    }

    /// <summary>Also between the two writes of a part that is not copied. A directory with wrong places would look like a good file.</summary>
    [Test]
    public void NothingIsWrittenAfterAFailure([Values(0, 1, 2)] int writes)
    {
        var output = new CheckedStream { FailAfter = writes };
        using var package = new PackageWriter(output);
        var failure = Assert.Throws<IOException>(() =>
        {
            package.AddPart("photo.jpg", Photo, compress: false);
            package.Finish();
        });
        Assert.That(Assert.Throws<InvalidOperationException>(() => package.AddPart("a", Text))!.InnerException, Is.SameAs(failure));
        Assert.That(Assert.Throws<InvalidOperationException>(package.Finish)!.InnerException, Is.SameAs(failure));
        Assert.That(output.Writes, Is.EqualTo(writes + 1));

        using var unflushed = new PackageWriter(new CheckedStream { FailToFlush = true });
        Assert.That(unflushed.Finish, Throws.InstanceOf<IOException>());
        Assert.That(unflushed.Finish, Throws.InvalidOperationException);
    }

    [Test]
    public void UseAfterTheEnd()
    {
        var output = new MemoryStream();
        var package = new PackageWriter(output);
        Write(package);
        var length = output.Length;
        Assert.That(() => package.AddPart("a", Text), Throws.InvalidOperationException);
        Assert.That(package.Finish, Throws.InvalidOperationException);
        package.Dispose();
        package.Dispose();
        Assert.That(() => package.AddPart("a", Text), Throws.InstanceOf<ObjectDisposedException>());
        Assert.That(package.Finish, Throws.InstanceOf<ObjectDisposedException>());
        Assert.That(output.Length, Is.EqualTo(length));

        // The memory that the stream reads stays until it is done.
        var closing = new CheckedStream { OnWrite = () => package.Dispose() };
        package = new PackageWriter(closing);
        package.AddPart("a", Text);
        Assert.That(package.Finish, Throws.InstanceOf<ObjectDisposedException>());
        Assert.That(closing.Written.ToArray(), Is.EqualTo(Start("a")));

        static byte[] Start(string name)
        {
            var start = new MemoryStream();
            using var other = new PackageWriter(start);
            other.AddPart(name, Text);
            return start.ToArray();
        }
    }

    [Test]
    public void WrongArguments()
    {
        Assert.That(() => new PackageWriter(null!), Throws.ArgumentNullException);
        Assert.That(() => new PackageWriter(new MemoryStream([], false)), Throws.ArgumentException);
        using var package = new PackageWriter(new MemoryStream());
        Assert.That(() => package.AddPart(null!, Text), Throws.ArgumentNullException);

        foreach (var name in new[] { "", "/a", new string('ä', 32768) })
            Assert.That(() => package.AddPart(name, Text), Throws.ArgumentException);

        package.AddPart(new string('a', 65535), Text);
        package.Finish();
    }
}
