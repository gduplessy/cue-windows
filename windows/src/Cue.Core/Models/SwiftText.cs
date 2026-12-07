// Support helpers for the Swift ports (not a ported file): Swift String semantics
// (grapheme-cluster counts, CharacterSet trimming) that .NET does not provide directly.

using System.Globalization;
using System.Text;

namespace Cue.Core.Models;

internal static class SwiftText
{
    /// <summary>Swift <c>String.count</c>: number of extended grapheme clusters.</summary>
    public static int CharacterCount(string text) => new StringInfo(text).LengthInTextElements;

    /// <summary>Swift <c>String.prefix(n)</c> over grapheme clusters.</summary>
    public static string PrefixCharacters(string text, int count)
    {
        var info = new StringInfo(text);
        return count >= info.LengthInTextElements ? text : info.SubstringByTextElements(0, count);
    }

    /// <summary>Swift <c>CharacterSet.newlines</c>.</summary>
    public static bool IsNewline(char c) =>
        c is '\n' or '\u000B' or '\u000C' or '\r' or '\u0085' or '\u2028' or '\u2029';

    /// <summary>Swift <c>CharacterSet.whitespacesAndNewlines</c>.</summary>
    public static bool IsWhitespaceOrNewline(char c) => char.IsWhiteSpace(c) || IsNewline(c);

    /// <summary>Swift <c>trimmingCharacters(in: .whitespacesAndNewlines)</c>.</summary>
    public static string TrimWhitespaceAndNewlines(string text) => Trim(text, IsWhitespaceOrNewline);

    /// <summary>Swift <c>CharacterSet.controlCharacters</c> (general categories Cc and Cf).</summary>
    public static bool IsControlCharacter(char c)
    {
        var category = char.GetUnicodeCategory(c);
        return category is UnicodeCategory.Control or UnicodeCategory.Format;
    }

    /// <summary>Swift <c>CharacterSet.punctuationCharacters</c> (general categories P*).</summary>
    public static bool IsPunctuation(char c) => char.IsPunctuation(c);

    /// <summary>Swift <c>CharacterSet.letters</c> (general categories L* and M*).</summary>
    public static bool IsLetter(char c)
    {
        var category = char.GetUnicodeCategory(c);
        return char.IsLetter(c)
            || category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
    }

    /// <summary>Swift <c>CharacterSet.uppercaseLetters</c> (general categories Lu and Lt).</summary>
    public static bool IsUppercaseLetter(char c)
    {
        var category = char.GetUnicodeCategory(c);
        return category is UnicodeCategory.UppercaseLetter or UnicodeCategory.TitlecaseLetter;
    }

    /// <summary>Swift <c>CharacterSet.alphanumerics</c> (general categories L*, M* and N*) for a Unicode scalar.</summary>
    public static bool IsAlphanumeric(Rune scalar)
    {
        var category = Rune.GetUnicodeCategory(scalar);
        return Rune.IsLetter(scalar)
            || Rune.IsNumber(scalar)
            || category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
    }

    /// <summary>Swift <c>CharacterSet.nonBaseCharacters</c> (general categories M*) for a Unicode scalar.</summary>
    public static bool IsNonBaseCharacter(Rune scalar) =>
        Rune.GetUnicodeCategory(scalar) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    /// <summary>Swift <c>CharacterSet.decimalDigits</c> (general category Nd): whether any scalar of <paramref name="text"/> is a decimal digit.</summary>
    public static bool ContainsDecimalDigit(string text)
    {
        foreach (var scalar in text.EnumerateRunes())
        {
            if (Rune.IsDigit(scalar))
            {
                return true;
            }
        }
        return false;
    }

    public static string Trim(string text, Func<char, bool> shouldTrim)
    {
        var start = 0;
        var end = text.Length;
        while (start < end && shouldTrim(text[start]))
        {
            start++;
        }
        while (end > start && shouldTrim(text[end - 1]))
        {
            end--;
        }
        return text[start..end];
    }

    public static string Trim(string text, string characters) => Trim(text, characters.Contains);
}
