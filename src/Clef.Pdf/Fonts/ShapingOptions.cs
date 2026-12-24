using System;
using System.Runtime.InteropServices;

namespace Clef.Pdf;

/// <summary>The direction of a text.</summary>
public enum TextDirection
{
    /// <summary>That of the first letter.</summary>
    Auto = 0,

    /// <summary>Such as Latin.</summary>
    LeftToRight = 1,

    /// <summary>Such as Arabic and Hebrew.</summary>
    RightToLeft = 2,
}

/// <summary>Switches an OpenType feature of a font, for a part of a text or all of it.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct FontFeature
{
    // The layout of clefw_feature.
    private readonly uint tag;
    private readonly uint value;
    private readonly uint start;
    private readonly uint end;

    /// <summary>Switches a feature.</summary>
    /// <param name="tag">Four letters, such as "liga", "tnum" or "smcp".</param>
    /// <param name="value">0 is off, 1 is on, more chooses an alternate.</param>
    /// <param name="start">The first UTF-16 unit of the text.</param>
    /// <param name="end">The end of the part, or -1 for the end of the text.</param>
    public FontFeature(string tag, int value = 1, int start = 0, int end = -1)
    {
        Check.NotNull(tag, nameof(tag));

        if (value < 0 || start < 0 || end < -1)
            throw new ArgumentOutOfRangeException(value < 0 ? nameof(value) : start < 0 ? nameof(start) : nameof(end));

        this.tag = ShapingOptions.ParseTag(tag, nameof(tag));
        this.value = (uint)value;
        this.start = (uint)start;
        this.end = (uint)end;
    }
}

/// <summary>How a text is shaped. The default value suits most text.</summary>
public readonly struct ShapingOptions
{
    /// <summary>
    /// The direction of the text as a whole: where a line begins, and on which side of a word a full stop stands. Words of the other direction, and numbers, still run
    /// their own way.
    /// </summary>
    public TextDirection Direction { get; init; }

    /// <summary>
    /// The caller has split the text already: all of it has one script, and runs in <see cref="Direction"/>, even if its letters say something else.
    /// </summary>
    public bool IsSingleRun { get; init; }

    /// <summary>The script of all of the text as in ISO 15924, such as "Arab"; null takes it from the letters.</summary>
    public string? Script { get; init; }

    /// <summary>The language as in BCP 47, such as "sr"; some fonts have other letters for some languages.</summary>
    public string? Language { get; init; }

    /// <summary>Features to switch on or off.</summary>
    public ReadOnlyMemory<FontFeature> Features { get; init; }

    internal static string WriteTag(uint tag) => new([(char)(tag >> 24), (char)(tag >> 16 & 255), (char)(tag >> 8 & 255), (char)(tag & 255)]);

    internal static uint ParseTag(string tag, string name)
    {
        uint result = 0;

        foreach (var c in tag.Length == 4 ? tag : "")
            result = result << 8 | (c is >= ' ' and <= '~' ? c : 0u);

        return tag.Length == 4 && (result & 0xFF) != 0 ? result : throw new ArgumentException("A tag has four ASCII characters.", name);
    }
}
