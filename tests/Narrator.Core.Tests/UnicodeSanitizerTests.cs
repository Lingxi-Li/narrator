using Narrator.Core.TextProcessing;
using Xunit;

namespace Narrator.Core.Tests;

public sealed class UnicodeSanitizerTests
{
    [Fact]
    public void SanitizeForXml10_StripsIllegalControlCharsAndUnpairedSurrogates()
    {
        string input = "A\u0000\u0001\u0008\t\n\rB\uD800C\uDC00D\uFFFE\uFFFFE";

        string sanitized = UnicodeSanitizer.SanitizeForXml10(input);

        Assert.Equal("A\t\n\rBCDE", sanitized);
        Assert.True(UnicodeSanitizer.ContainsInvalidXmlCharacters(input));
        Assert.False(UnicodeSanitizer.ContainsInvalidXmlCharacters(sanitized));
    }

    [Fact]
    public void SanitizeForXml10_PreservesValidSurrogatePairs()
    {
        // U+1F600 (grinning face) and U+20000 (CJK Extension B ideograph)
        string input = "Hi \uD83D\uDE00 \uD840\uDC00!";

        string sanitized = UnicodeSanitizer.SanitizeForXml10(input);

        Assert.Equal(input, sanitized);
        Assert.False(UnicodeSanitizer.ContainsInvalidXmlCharacters(input));
    }

    [Fact]
    public void StripInvisibleFormatCharacters_RemovesBomZwspSoftHyphenAndWordJoinerOnly()
    {
        // U+FEFF (BOM), U+200B (ZWSP), U+00AD (soft hyphen), U+2060 (word joiner) are removed,
        // while emoji ZWJ (U+200D) and ordinary characters are preserved.
        string input = "\uFEFFHello\u200B wo\u00ADrld\u2060 \uD83D\uDC69\u200D\uD83D\uDCBB!";

        string cleaned = UnicodeSanitizer.StripInvisibleFormatCharacters(input);

        Assert.Equal("Hello world \uD83D\uDC69\u200D\uD83D\uDCBB!", cleaned);
    }
}
