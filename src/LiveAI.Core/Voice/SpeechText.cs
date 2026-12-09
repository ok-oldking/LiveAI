using System.Text;
using System.Text.RegularExpressions;

namespace LiveAI.Core.Voice;

/// <summary>Splits a growing reply into finished sentences and cleans text for TTS models.</summary>
public static partial class SpeechText
{
    [GeneratedRegex(@"[.!?。！？]+[""'”’）)\]]*|\n[ \t]*\n")]
    private static partial Regex SentenceEnd();

    /// <summary>
    /// Finished sentences of a reply that may still be streaming, and how many characters they
    /// consumed. A final call also returns the unterminated remainder as the last sentence.
    /// </summary>
    public static (List<string> Sentences, int Consumed) CompletedSentences(string text, bool final)
    {
        var sentences = new List<string>();
        int start = 0, consumed = 0;
        // A blank line also ends a sentence: tables and lists carry no punctuation, and a whole
        // table in one request makes autoregressive TTS models loop.
        foreach (Match match in SentenceEnd().Matches(text))
        {
            var punctuationStart = match.Index;
            var end = match.Index + match.Length;
            if (string.IsNullOrWhiteSpace(match.Value))
            {
                if (punctuationStart < start) continue;
                var paragraph = text[start..punctuationStart].Trim();
                if (paragraph.Length > 0) sentences.Add(paragraph);
                while (end < text.Length && char.IsWhiteSpace(text[end])) end++;
                start = consumed = end;
                continue;
            }
            // "3.5" is a number, not a sentence end.
            if (text[punctuationStart] == '.' && punctuationStart > 0 && end < text.Length
                && char.IsDigit(text[punctuationStart - 1]) && char.IsDigit(text[end]))
                continue;
            // "costs 3." may still stream into "costs 3.5 dollars."
            if (!final && end == text.Length && match.Value == "." && punctuationStart > 0 && char.IsDigit(text[punctuationStart - 1]))
                break;
            if (end < text.Length && !char.IsWhiteSpace(text[end]) && match.Value.IndexOfAny(['。', '！', '？']) < 0)
                continue;
            var sentence = text[start..end].Trim();
            if (sentence.Length > 0) sentences.Add(sentence);
            while (end < text.Length && char.IsWhiteSpace(text[end])) end++;
            start = consumed = end;
        }
        if (final)
        {
            var remainder = text[start..].Trim();
            if (remainder.Length > 0) sentences.Add(remainder);
            consumed = text.Length;
        }
        return (sentences, consumed);
    }

    [GeneratedRegex(@"(?m)^\s*[-*•]\s+")]
    private static partial Regex Bullet();

    /// <summary>A sentence's identity, ignoring spacing and bullets that change while streaming.</summary>
    public static string Key(string text)
    {
        var bullets = new HashSet<int>();
        foreach (Match match in Bullet().Matches(text))
            for (var i = match.Index; i < match.Index + match.Length; i++) bullets.Add(i);
        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
            if (!char.IsWhiteSpace(text[i]) && !bullets.Contains(i)) builder.Append(text[i]);
        return builder.ToString();
    }

    public const string SentenceClosingCharacters = ".!?。！？…\"'”’）)]」』";

    // ------------------------------------------------------------------
    // Text preparation for autoregressive TTS models

    [GeneratedRegex(@"[★☆•▪▫▸▹►◄◆◇■□●○✓✔✕✖✗✘─━═│┃☀-➿]+|\uD83C[\uDF00-\uDFFF]|\uD83D[\uDC00-\uDFFF]|\uD83E[\uDC00-\uDEFF]")]
    private static partial Regex DecorativeSymbols();
    [GeneratedRegex(@"[​-‏⁠﻿︎️⃣]+")]
    private static partial Regex InvisibleCharacters();
    [GeneratedRegex(@"[ 　]+")]
    private static partial Regex UnicodeSpaces();
    [GeneratedRegex(@"[①-⑳]")]
    private static partial Regex CircledNumbers();
    [GeneratedRegex(@"~~|[*_`]+")]
    private static partial Regex MarkdownFormatting();
    [GeneratedRegex(@"[一-鿿぀-ヿ가-힯]")]
    private static partial Regex Cjk();
    [GeneratedRegex(@"[ \t]+(?=[一-鿿㐀-䶿぀-ヿ])")]
    private static partial Regex SpaceBeforeCj();
    [GeneratedRegex(@"(?<=[一-鿿㐀-䶿぀-ヿ])[ \t]+(?=\d)")]
    private static partial Regex SpaceCjToDigit();
    [GeneratedRegex(@"[ \t]*[（(][^()（）]*[）)]")]
    private static partial Regex Parenthetical();

    private const string TerminalPunctuation = ".!?。！？…";

    /// <summary>
    /// Clean markdown, tables and symbols, and end with punctuation. Autoregressive models such as
    /// Higgs Audio miss the end of chunk, mispronounce symbols or loop on raw markup.
    /// </summary>
    public static string PrepareForTts(string text)
    {
        var s = InvisibleCharacters().Replace(text, "");
        s = UnicodeSpaces().Replace(s, " ");
        s = MarkdownFormatting().Replace(s, "");
        var cjk = Cjk().IsMatch(s);
        var separator = cjk ? "，" : ", ";
        var range = cjk ? "到" : " to ";
        var approx = cjk ? "约" : "about ";

        // Drop parenthetical glosses and asides.
        while (true)
        {
            var updated = Parenthetical().Replace(s, "");
            if (updated == s) break;
            s = updated;
        }
        s = Regex.Replace(s, "([：:])\\s*✅", cjk ? "$1可以" : "$1 yes");
        s = Regex.Replace(s, "([：:])\\s*❌", cjk ? "$1不行" : "$1 no");
        s = DecorativeSymbols().Replace(s, " ");
        var circledSuffix = cjk ? "、" : ", ";
        s = CircledNumbers().Replace(s, m => $"{separator}{m.Value[0] - 0x2460 + 1}{circledSuffix}");
        s = Regex.Replace(s, @"(?m)^[ \t]*(?:#{1,6}|>+|[+\-–—－])[ \t]+", "");
        s = Regex.Replace(s, @"(\d+(?:\.\d+)?)\s*[～~–—\-－]\s*(\d+(?:\.\d+)?)", $"$1{range}$2");
        s = Regex.Replace(s, @"(?<!\d)[～~≈]\s*(\d)", $"{approx}$1");
        s = Regex.Replace(s, @"\s*≈\s*", cjk ? "约等于" : " about ");
        s = Regex.Replace(s, "[～~]+", separator);
        s = Regex.Replace(s, @"\s*(?:->|=>|[→⇒])\s*", range);
        s = Regex.Replace(s, @"\s*[←↔]\s*", separator);
        if (cjk)
        {
            s = Regex.Replace(s, @"(?:>=|≥)\s*", "大于等于");
            s = Regex.Replace(s, @"(?:<=|≤)\s*", "小于等于");
            s = Regex.Replace(s, @"(?:!=|≠)\s*", "不等于");
            s = Regex.Replace(s, @"(?<![<>=|\-])\s*[>＞]\s*(\d)", "大于$1");
            s = Regex.Replace(s, @"(?<![<>=|\-])\s*[<＜]\s*(\d)", "小于$1");
            s = Regex.Replace(s, @"±\s*(\d)", "正负$1");
            s = Regex.Replace(s, @"(\d)\s*×\s*(\d)", "$1乘$2");
            s = Regex.Replace(s, @"(\d)\s*÷\s*(\d)", "$1除以$2");
            s = Regex.Replace(s, @"\s*[+＋]\s*", "加");
        }
        else
        {
            s = Regex.Replace(s, @"(?:>=|≥)\s*", "at least ");
            s = Regex.Replace(s, @"(?:<=|≤)\s*", "at most ");
            s = Regex.Replace(s, @"\s*(?:!=|≠)\s*", " not equal to ");
            s = Regex.Replace(s, @"(?<![<>=|\-])\s*[>＞]\s*(\d)", " greater than $1");
            s = Regex.Replace(s, @"(?<![<>=|\-])\s*[<＜]\s*(\d)", " less than $1");
            s = Regex.Replace(s, @"±\s*(\d)", "plus or minus $1");
            s = Regex.Replace(s, @"(\d)\s*×\s*(\d)", "$1 times $2");
            s = Regex.Replace(s, @"(\d)\s*÷\s*(\d)", "$1 divided by $2");
            s = s.Replace("＋", "+");
        }
        s = Regex.Replace(s, @"×\s*(\d)", " $1");
        s = Regex.Replace(s, @"\s*[—–－]{1,2}\s*|[ \t]+-[ \t]+|\s*·\s*|\s*／\s*|[ \t]+/[ \t]+", separator);
        s = Regex.Replace(s, @"[ \t]*[\r\n]+[ \t]*|\t+", separator);
        s = Regex.Replace(s, "[ ]{2,}", " ").Trim();
        if (cjk)
        {
            s = Regex.Replace(s, @"[ \t]+([，。！？；：、])", "$1");
            s = Regex.Replace(s, @"[，,]\s*[，,]+", "，");
            s = Regex.Replace(s, @"、\s*[、，,]+", "、");
            s = Regex.Replace(s, @"([：:；;。！？!?])\s*[，,]+", "$1");
            // Byte-level BPE merges a leading space with the first byte of a CJK character.
            s = SpaceBeforeCj().Replace(s, "");
            s = SpaceCjToDigit().Replace(s, "");
        }
        else
        {
            s = Regex.Replace(s, @",\s*,+", ", ");
            s = Regex.Replace(s, @"([:;!?\.])\s*,+", "$1");
        }
        s = s.Trim(' ', '，', ',', '\t', '\r', '\n');
        if (!s.Any(char.IsLetterOrDigit)) return "";
        s = Regex.Replace(s, "[：:;；、]+$", "").TrimEnd();
        if (s.Length == 0 || !s.Any(char.IsLetterOrDigit)) return "";
        if (!TerminalPunctuation.Contains(s[^1])) s += cjk ? "。" : ".";
        return s;
    }
}
