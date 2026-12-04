using System.Text;
using System.Xml.Linq;
using Narrator.Core.Config;

namespace Narrator.Core.TextProcessing;

public readonly record struct SsmlBuildResult(string Ssml, int Utf8ByteCount, int BreakCount);

public static class SsmlBuilder
{
    public static readonly XNamespace SsmlNamespace = "http://www.w3.org/2001/10/synthesis";

    public static string Build(string sanitizedText, AppConfig config)
    {
        return BuildWithMetrics(sanitizedText, config).Ssml;
    }

    public static SsmlBuildResult BuildWithMetrics(string sanitizedText, AppConfig config)
    {
        string safeText = UnicodeSanitizer.SanitizeForXml10(sanitizedText);

        var voiceElement = new XElement(
            SsmlNamespace + "voice",
            new XAttribute("name", config.AzureSpeech.VoiceName));

        XElement contentContainer = voiceElement;
        if (!config.Ssml.IsDefaultRate || !config.Ssml.IsDefaultPitch)
        {
            var prosodyElement = new XElement(SsmlNamespace + "prosody");
            if (!config.Ssml.IsDefaultRate)
            {
                prosodyElement.Add(new XAttribute("rate", config.Ssml.Rate));
            }

            if (!config.Ssml.IsDefaultPitch)
            {
                prosodyElement.Add(new XAttribute("pitch", config.Ssml.Pitch));
            }

            voiceElement.Add(prosodyElement);
            contentContainer = prosodyElement;
        }

        int breakCount = AppendContentNodes(contentContainer, safeText, config.Ssml.CjkLatinBreakMs);

        var speakElement = new XElement(
            SsmlNamespace + "speak",
            new XAttribute("version", "1.0"),
            new XAttribute(XNamespace.Xml + "lang", config.Ssml.Lang),
            voiceElement);

        string ssml = speakElement.ToString(SaveOptions.DisableFormatting);
        int utf8ByteCount = Encoding.UTF8.GetByteCount(ssml);

        return new SsmlBuildResult(ssml, utf8ByteCount, breakCount);
    }

    internal static bool IsCjkCodePoint(int codePoint)
    {
        return (codePoint >= 0x4E00 && codePoint <= 0x9FFF)
            || (codePoint >= 0x3400 && codePoint <= 0x4DBF)
            || (codePoint >= 0x20000 && codePoint <= 0x2FA1F);
    }

    internal static bool IsAsciiAlphanumeric(int codePoint)
    {
        return (codePoint >= 'A' && codePoint <= 'Z')
            || (codePoint >= 'a' && codePoint <= 'z')
            || (codePoint >= '0' && codePoint <= '9');
    }

    private static int AppendContentNodes(XElement container, string text, int cjkLatinBreakMs)
    {
        if (text.Length == 0)
        {
            return 0;
        }

        if (cjkLatinBreakMs <= 0)
        {
            container.Add(new XText(text));
            return 0;
        }

        string breakTime = $"{cjkLatinBreakMs}ms";
        var buffer = new StringBuilder(text.Length);
        var pendingHorizontalWhitespace = new StringBuilder();
        CharClass lastSignificant = CharClass.Other;
        int breakCount = 0;

        int index = 0;
        while (index < text.Length)
        {
            int codePoint = char.ConvertToUtf32(text, index);
            int charLen = codePoint > 0xFFFF ? 2 : 1;

            if (codePoint == ' ' || codePoint == '\t')
            {
                pendingHorizontalWhitespace.Append(text, index, charLen);
                index += charLen;
                continue;
            }

            CharClass current = Classify(codePoint);
            bool isCjkLatinBoundary = (lastSignificant == CharClass.Cjk && current == CharClass.Latin)
                                   || (lastSignificant == CharClass.Latin && current == CharClass.Cjk);

            if (isCjkLatinBoundary)
            {
                if (buffer.Length > 0)
                {
                    container.Add(new XText(buffer.ToString()));
                    buffer.Clear();
                }

                // Replace intervening horizontal space with the explicit pause break to avoid double pause.
                pendingHorizontalWhitespace.Clear();
                container.Add(new XElement(SsmlNamespace + "break", new XAttribute("time", breakTime)));
                breakCount++;
            }
            else if (pendingHorizontalWhitespace.Length > 0)
            {
                buffer.Append(pendingHorizontalWhitespace);
                pendingHorizontalWhitespace.Clear();
            }

            buffer.Append(text, index, charLen);
            lastSignificant = current;
            index += charLen;
        }

        if (pendingHorizontalWhitespace.Length > 0)
        {
            buffer.Append(pendingHorizontalWhitespace);
        }

        if (buffer.Length > 0)
        {
            container.Add(new XText(buffer.ToString()));
        }

        return breakCount;
    }

    private static CharClass Classify(int codePoint)
    {
        if (IsCjkCodePoint(codePoint))
        {
            return CharClass.Cjk;
        }

        if (IsAsciiAlphanumeric(codePoint))
        {
            return CharClass.Latin;
        }

        return CharClass.Other;
    }

    private enum CharClass
    {
        Other = 0,
        Cjk = 1,
        Latin = 2,
    }
}
