using System;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Clef.Pdf;

/// <summary>Checks of arguments.</summary>
internal static class Check
{
    // 0 times a number is 0, but not for infinity and "not a number".
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsFinite(float a) => a * 0f == 0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsFinite(float a, float b) => a * 0f + b * 0f == 0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsFinite(float a, float b, float c, float d) => a * 0f + b * 0f + (c * 0f + d * 0f) == 0f;

    public static bool IsFinite(in Matrix3x2 m) => IsFinite(m.M11, m.M12, m.M21, m.M22) && IsFinite(m.M31, m.M32);

    public static bool IsFinite(ReadOnlySpan<float> numbers)
    {
        var sum = 0f;

        foreach (var x in numbers)
            sum += x * 0f;

        return sum == 0f;
    }

    /// <summary>As a byte.</summary>
    public static uint Opacity(float opacity)
    {
        if (!(opacity >= 0 && opacity <= 1))
            throw new ArgumentOutOfRangeException(nameof(opacity), opacity, "An opacity is from 0 to 1.");

        return (uint)(opacity * 255 + 0.5f);
    }

    public static void NotNull([NotNull] object? value, string name)
    {
        if (value is null)
            ThrowNull(name);
    }

    [DoesNotReturn]
    private static void ThrowNull(string name) => throw new ArgumentNullException(name);

    [DoesNotReturn]
    public static void NotFinite() => throw new ArgumentException("A coordinate or length is not a number, or infinite.");

    public static void FontSize(float size)
    {
        if (!(size > 0) || !IsFinite(size))
            throw new ArgumentOutOfRangeException(nameof(size), size, "A font size is greater than 0.");
    }

    /// <summary>For records and files; the native library counts bytes in 32 bits.</summary>
    public static int Length(long length) =>
        length <= int.MaxValue ? (int)length : throw new PdfException(PdfError.TooLarge, "One part of a page needs more than 2 GiB.");
}
