using System;
using System.Runtime.InteropServices;

namespace Clef.Pdf;

/// <summary>What can be changed in a variable font, such as its weight.</summary>
public readonly struct FontAxis
{
    /// <summary>Four letters: "wght" is the weight, "wdth" the width, "opsz" the size of the text, "slnt" the slant.</summary>
    public string Tag { get; }

    /// <summary>The name in the font, in English if there is that. May be empty.</summary>
    public string Name { get; }

    /// <summary>The lowest value.</summary>
    public float Minimum { get; }

    /// <summary>The value that the font has without <see cref="PdfFont.CreateInstance"/>.</summary>
    public float Default { get; }

    /// <summary>The highest value.</summary>
    public float Maximum { get; }

    internal FontAxis(string tag, string name, float minimum, float standard, float maximum) => (Tag, Name, Minimum, Default, Maximum) = (tag, name, minimum, standard, maximum);

    /// <summary>Such as "wght 100-400-900".</summary>
    public override string ToString() => FormattableString.Invariant($"{Tag} {Minimum}-{Default}-{Maximum}");
}

/// <summary>A place on a <see cref="FontAxis"/>.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct FontAxisValue
{
    // The layout of clefw_axis.
    private readonly uint tag;
    private readonly float value;

    /// <summary>Chooses a place.</summary>
    /// <param name="tag">Of the axis, such as "wght".</param>
    /// <param name="value">In the units of the axis: 700 is a bold weight. A value outside of the axis becomes its lowest or highest one.</param>
    public FontAxisValue(string tag, float value)
    {
        Check.NotNull(tag, nameof(tag));

        if (!Check.IsFinite(value))
            Check.NotFinite();

        this.tag = ShapingOptions.ParseTag(tag, nameof(tag));
        this.value = value;
    }
}
