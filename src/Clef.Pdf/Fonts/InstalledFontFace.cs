using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
#if NET8_0_OR_GREATER
using System.Runtime.CompilerServices;
#endif
using System.Runtime.InteropServices;
using Clef.Pdf.Native;

namespace Clef.Pdf;

/// <summary>A font in a file, of which only names and style have been read.</summary>
public sealed unsafe class InstalledFontFace
{
    /// <summary>The file.</summary>
    public string Path { get; }

    /// <summary>Which font of the file, from 0.</summary>
    public int FaceIndex { get; }

    /// <summary>The name of the family. English, when the font has an English name.</summary>
    public string FamilyName { get; }

    /// <summary>The names that <see cref="InstalledFonts.Find"/> knows it by, as in <see cref="PdfFont.FamilyNames"/>.</summary>
    public IReadOnlyList<string> FamilyNames { get; }

    /// <summary>The name of the style, such as "Bold Italic".</summary>
    public string StyleName { get; }

    /// <summary>A name without spaces that belongs to one font only, such as "Lato-Bold". Empty when the font has none.</summary>
    public string PostScriptName { get; }

    /// <summary>From 1 to 1000: 400 is regular, 700 bold.</summary>
    public int Weight { get; }

    /// <summary>From 1 (very narrow) to 9 (very wide); 5 is normal.</summary>
    public int Width { get; }

    /// <summary>Whether the letters lean.</summary>
    public PdfFontSlant Slant { get; }

    internal IReadOnlyList<string> Families { get; }

    internal IReadOnlyList<string> LegacyFamilies { get; }

    /// <summary>Some fonts give the same numbers to "Regular" and "Ornaments"; then the plain one is meant.</summary>
    internal bool IsPlainStyle { get; }

    /// <summary>macOS marks fonts for its own use with a dot. Without a name, nobody can ask for it.</summary>
    internal bool IsHidden { get; }

    private InstalledFontFace(string path, ScanHandle scan, uint index)
    {
        NativeError.Check(NativeMethods.clefw_scan_style(scan, index, out var style));
        Path = path;
        FaceIndex = (int)index;
        FamilyName = ReadName(scan, index, FaceName.Family);
        StyleName = ReadName(scan, index, FaceName.Subfamily);
        PostScriptName = ReadName(scan, index, FaceName.PostScript);
        Families = ReadNames(scan, index, FaceName.Families);
        LegacyFamilies = ReadNames(scan, index, FaceName.LegacyFamilies);
        FamilyNames = Array.AsReadOnly(Families.Concat(LegacyFamilies).Distinct().ToArray());
        Weight = (int)style.Weight;
        Width = (int)style.Width;
        Slant = (PdfFontSlant)style.Slant;
        IsPlainStyle = (style.Flags & FaceFlags.PlainStyle) != 0;
        IsHidden = FamilyName.Length == 0 || FamilyNames.Any(x => x[0] == '.');
    }

    /// <summary>Whether the font has a character. Reads only the part of the file that says so; false when the file is gone or damaged.</summary>
    /// <param name="codepoint">The Unicode number of the character.</param>
    public bool HasGlyph(int codepoint)
    {
        var glyph = 0u;
        Read(Path, (context, length) => NativeMethods.clefw_scan_glyph(Reader, context, length, (uint)FaceIndex, (uint)codepoint, out glyph));
        return glyph != 0;
    }

    /// <summary>Reads the whole file and opens the font.</summary>
    /// <param name="shapingScale">As in <see cref="PdfFont.Open"/>.</param>
    /// <exception cref="IOException">The file cannot be opened.</exception>
    /// <exception cref="PdfException">The font is damaged, or the file cannot be read to its end.</exception>
    public PdfFont Open(int shapingScale = 0) => Use(Path, (context, length) => PdfFont.OpenFile(Reader, context, length, FaceIndex, shapingScale));

    /// <summary>Family and style.</summary>
    public override string ToString() => $"{FamilyName} {StyleName}";

    /// <summary>The fonts before the first damaged one. Empty when the file is not a font.</summary>
    internal static IReadOnlyList<InstalledFontFace> Read(string path)
    {
        NativeError.EnsureLibrary();
        var faces = new List<InstalledFontFace>();
        Read(path, (context, length) =>
        {
            var status = NativeMethods.clefw_scan_open(Reader, context, length, out var opened);

            if (status != 0)
                return status;

            using var scan = opened;

            for (var i = 0u; i < NativeMethods.clefw_scan_count(scan); i++)
                faces.Add(new InstalledFontFace(path, scan, i));

            return 0;
        });
        return faces;
    }

    private static string ReadName(ScanHandle scan, uint face, FaceName kind, int index = 0)
    {
        NativeError.Check(NativeMethods.clefw_scan_name(scan, face, kind, (uint)index, out var text, out var length));
        return length == 0 ? "" : new string(text, 0, (int)length);
    }

    private static IReadOnlyList<string> ReadNames(ScanHandle scan, uint face, FaceName kind)
    {
        var names = new List<string>();

        for (var i = 0; ReadName(scan, face, kind, i) is { Length: > 0 } name; i++)
        {
            if (!names.Contains(name))
                names.Add(name);
        }

        return names;
    }

    // ---- Files. The library reads them through a callback, and only the parts that it needs. ----

    internal static bool IsFileProblem(Exception exception) => exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or ArgumentException;

    /// <summary>The call gets the context for <see cref="Reader"/>, and the length of the file.</summary>
    private static T Use<T>(string path, Func<nint, ulong, T> call)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
        var handle = GCHandle.Alloc(stream);

        try
        {
            return call(GCHandle.ToIntPtr(handle), (ulong)stream.Length);
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>Does nothing with files that cannot be read or are damaged.</summary>
    private static void Read(string path, Func<nint, ulong, int> scan)
    {
        try
        {
            var status = Use(path, scan);

            if (status != (int)Status.Format)
                NativeError.Check(status);
        }
        catch (Exception exception) when (IsFileProblem(exception))
        {
        }
    }

    /// <summary>clefw_read. No exception may pass through native code.</summary>
    private static int ReadPart(nint context, ulong offset, byte* data, uint length)
    {
        try
        {
            var stream = (FileStream)GCHandle.FromIntPtr(context).Target!;
            stream.Position = (long)offset;
#if NET8_0_OR_GREATER
            stream.ReadExactly(new Span<byte>(data, (int)length));
#else
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent((int)Math.Min(length, 64 * 1024));
            try
            {
                for (uint done = 0; done < length;)
                {
                    var read = stream.Read(buffer, 0, (int)Math.Min(length - done, (uint)buffer.Length));

                    if (read == 0)
                        return 1;

                    Marshal.Copy(buffer, 0, (nint)(data + done), read);
                    done += (uint)read;
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
#endif
            return 0;
        }
        catch (Exception)
        {
            return 1;
        }
    }

#if NET8_0_OR_GREATER
    private static readonly nint Reader = (nint)(delegate* unmanaged[Cdecl]<nint, ulong, byte*, uint, int>)&ReadFromNative;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadFromNative(nint context, ulong offset, byte* data, uint length) => ReadPart(context, offset, data, length);
#else
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadFunction(nint context, ulong offset, byte* data, uint length);

    // Static, so that it lives as long as native code can call it.
    private static readonly ReadFunction Function = ReadPart;
    private static readonly nint Reader = Marshal.GetFunctionPointerForDelegate(Function);
#endif
}
