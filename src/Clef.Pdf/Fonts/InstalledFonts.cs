using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Clef.Pdf;

/// <summary>
/// The fonts in the font folders of the system, as they were when they were read. That takes some time, so keep the object. It never changes, and any number of threads can
/// use it.
/// </summary>
public sealed class InstalledFonts
{
    // Folders may link to each other in circles.
    private const int MaxDepth = 8;
    private const int MaxFolders = 20_000;

    private readonly Dictionary<string, List<InstalledFontFace>> byFamily = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<InstalledFontFace>> byLegacyFamily = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The names of all families, sorted. Those that macOS keeps for itself, which begin with a dot, are only in <see cref="Faces"/>.</summary>
    public IReadOnlyList<string> Families { get; }

    /// <summary>All fonts that could be read, in the order of the folders.</summary>
    public IReadOnlyList<InstalledFontFace> Faces { get; }

    private InstalledFonts(IEnumerable<string> paths)
    {
        var faces = new List<InstalledFontFace>();
        var families = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in FindFiles(paths))
        {
            foreach (var face in InstalledFontFace.Read(path))
            {
                faces.Add(face);
                Add(byFamily, face.Families, face);
                Add(byLegacyFamily, face.LegacyFamilies, face);

                if (!face.IsHidden)
                    families.Add(face.FamilyName);
            }
        }

        Faces = faces.AsReadOnly();
        Families = Array.AsReadOnly(families.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray());

        static void Add(Dictionary<string, List<InstalledFontFace>> index, IReadOnlyList<string> names, InstalledFontFace face)
        {
            foreach (var name in names)
            {
                if (!index.TryGetValue(name, out var entries))
                    index[name] = entries = [];

                // Names that differ only in case.
                if (entries.Count == 0 || !ReferenceEquals(entries[entries.Count - 1], face))
                    entries.Add(face);
            }
        }
    }

    /// <summary>Reads the names of all fonts in <see cref="GetFolders"/>. Files that cannot be read, or are no fonts, are left out.</summary>
    public static InstalledFonts Load() => new(GetFolders());

    /// <summary>The same for places that the caller chooses, such as a folder that comes with a program.</summary>
    /// <param name="paths">Folders, which are searched with all folders in them, and font files: .ttf, .otf, .ttc and .otc. When two fonts are equal, the earlier one is found.</param>
    public static InstalledFonts Load(IEnumerable<string> paths)
    {
        Check.NotNull(paths, nameof(paths));
        return new InstalledFonts(paths);
    }

    /// <summary>The folders in which this system keeps fonts, whether they exist or not. Those of the user come first.</summary>
    public static IReadOnlyList<string> GetFolders()
    {
        var folders = new List<string>();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            Add(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Fonts");
            Add(Environment.GetFolderPath(Environment.SpecialFolder.Fonts));
            Add(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            Add(home, "Library", "Fonts");
            Add("/Library/Fonts");
            Add("/Network/Library/Fonts");
            Add("/System/Library/Fonts");

            // Fonts that macOS downloads when they are first used.
            foreach (var folder in List("/System/Library/AssetsV2", Directory.GetDirectories))
            {
                if (Path.GetFileName(folder).StartsWith("com_apple_MobileAsset_Font", StringComparison.Ordinal))
                    Add(folder);
            }
        }
        else
        {
            var userData = Environment.GetEnvironmentVariable("XDG_DATA_HOME");

            if (string.IsNullOrEmpty(userData))
                Add(home, ".local", "share", "fonts");
            else
                Add(userData!, "fonts");

            Add(home, ".fonts");
            var systemData = Environment.GetEnvironmentVariable("XDG_DATA_DIRS");

            foreach (var folder in (string.IsNullOrEmpty(systemData) ? "/usr/local/share:/usr/share" : systemData!).Split(':'))
                Add(folder, "fonts");

            Add("/usr/local/share/fonts");
            Add("/usr/share/fonts");
            Add("/usr/share/X11/fonts");
            Add("/usr/lib/X11/fonts");
            Add("/run/current-system/sw/share/X11/fonts");
        }

        return folders.AsReadOnly();

        void Add(string root, params string[] parts)
        {
            // Without a root the result would be relative to the current folder.
            if (string.IsNullOrEmpty(root))
                return;

            var folder = parts.Aggregate(root, Path.Combine);

            if (!folders.Contains(folder))
                folders.Add(folder);
        }
    }

    // ---- Search ----

    /// <summary>The font of a family that is closest to a style, chosen as in CSS: first by width, then by slant, then by weight. Null when the family is not there.</summary>
    /// <param name="family">Its name, in any language of the font; case does not matter.</param>
    /// <param name="weight">From 1 to 1000: 400 is regular, 700 bold.</param>
    /// <param name="width">From 1 (very narrow) to 9 (very wide); 5 is normal.</param>
    /// <param name="slant">Whether the letters lean.</param>
    public InstalledFontFace? Find(string family, int weight = 400, int width = 5, PdfFontSlant slant = PdfFontSlant.Upright) =>
        FindAll(family, weight, width, slant) is { Count: > 0 } faces ? faces[0] : null;

    /// <summary>All fonts of a family, the one that <see cref="Find"/> returns first, then the next best. Empty when the family is not there.</summary>
    /// <param name="family">Its name, in any language of the font; case does not matter.</param>
    /// <param name="weight">From 1 to 1000.</param>
    /// <param name="width">From 1 to 9.</param>
    /// <param name="slant">Whether the letters lean.</param>
    public IReadOnlyList<InstalledFontFace> FindAll(string family, int weight = 400, int width = 5, PdfFontSlant slant = PdfFontSlant.Upright)
    {
        Check.NotNull(family, nameof(family));
        CheckStyle(weight, width, slant);

        // Names from before families had more than four fonts, such as "Lato Light", only count when no family is called so today.
        if (!byFamily.TryGetValue(family, out var faces) && !byLegacyFamily.TryGetValue(family, out faces))
            return [];

        return Order(faces, weight, width, slant);
    }

    /// <summary>
    /// A font that has a character, for text whose own font does not have it. Opens one file after the other until it is found, so keep the result.
    /// </summary>
    /// <param name="codepoint">The Unicode number of the character.</param>
    /// <param name="weight">From 1 to 1000. The family is the first that has the character; the style only chooses in it.</param>
    /// <param name="width">From 1 to 9.</param>
    /// <param name="slant">Whether the letters lean.</param>
    /// <returns>Null when no font has it.</returns>
    public InstalledFontFace? FindFor(int codepoint, int weight = 400, int width = 5, PdfFontSlant slant = PdfFontSlant.Upright)
    {
        CheckStyle(weight, width, slant);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var first in Faces)
        {
            if (first.IsHidden || !seen.Add(first.FamilyName))
                continue;

            foreach (var face in Order(byFamily[first.FamilyName], weight, width, slant))
            {
                if (face.HasGlyph(codepoint))
                    return face;
            }
        }

        return null;
    }

    private static void CheckStyle(int weight, int width, PdfFontSlant slant)
    {
        if (weight is < 1 or > 1000 || width is < 1 or > 9)
            throw new ArgumentOutOfRangeException(weight is < 1 or > 1000 ? nameof(weight) : nameof(width));

        if ((uint)slant > 2)
            throw new ArgumentOutOfRangeException(nameof(slant));
    }

    /// <summary>The best match first. Equal fonts keep their order.</summary>
    private static IReadOnlyList<InstalledFontFace> Order(List<InstalledFontFace> faces, int weight, int width, PdfFontSlant slant)
    {
        return Array.AsReadOnly(faces.OrderBy(WidthRank).ThenBy(SlantRank).ThenBy(WeightRank).ThenBy(x => x.IsPlainStyle ? 0 : 1).ToArray());

        // Up to the normal width, narrower fonts win; above it, wider ones.
        int WidthRank(InstalledFontFace x) => Math.Abs(x.Width - width) + ((width <= 5 ? x.Width > width : x.Width < width) ? 1000 : 0);

        // Italic and oblique stand in for each other, and oblique is closer to upright.
        int SlantRank(InstalledFontFace x) => x.Slant == slant ? 0 : slant == PdfFontSlant.Oblique ? (x.Slant == PdfFontSlant.Italic ? 1 : 2) : x.Slant == PdfFontSlant.Oblique ? 1 : 2;

        // 400 and 500 stand in for each other first. Then lighter fonts for light text, and bolder ones for bold text.
        int WeightRank(InstalledFontFace x)
        {
            var isOther = weight is >= 400 and <= 500 && x.Weight is < 400 or > 500;
            return Math.Abs(x.Weight - weight) + ((weight < 450 ? x.Weight > weight : x.Weight < weight) ? 1000 : 0) + (isOther ? 10000 : 0);
        }
    }

    // ---- Files ----

    private static IEnumerable<string> FindFiles(IEnumerable<string> paths)
    {
        var folders = new HashSet<string>(StringComparer.Ordinal);
        var files = new HashSet<string>(StringComparer.Ordinal);

        foreach (var root in paths)
        {
            if (string.IsNullOrEmpty(root))
                continue;

            if (File.Exists(root))
            {
                if (files.Add(root))
                    yield return root;

                continue;
            }

            var pending = new Stack<(string Folder, int Depth)>();
            pending.Push((root, 0));

            while (pending.Count > 0 && folders.Count < MaxFolders)
            {
                var (folder, depth) = pending.Pop();

                if (!folders.Add(folder))
                    continue;

                foreach (var file in List(folder, Directory.GetFiles))
                {
                    if (Path.GetExtension(file).ToLowerInvariant() is ".ttf" or ".otf" or ".ttc" or ".otc" && files.Add(file))
                        yield return file;
                }

                if (depth == MaxDepth)
                    continue;

                foreach (var child in List(folder, Directory.GetDirectories).Reverse())
                    pending.Push((child, depth + 1));
            }
        }
    }

    private static IEnumerable<string> List(string folder, Func<string, string[]> list)
    {
        try
        {
            if (!Directory.Exists(folder))
                return [];

            var result = list(folder);
            Array.Sort(result, StringComparer.Ordinal);
            return result;
        }
        catch (Exception exception) when (InstalledFontFace.IsFileProblem(exception))
        {
            return [];
        }
    }
}
