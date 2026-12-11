using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Vortice.DirectWrite;
using YukkuriMovieMaker.Plugin.Effects;

namespace VariableFontEffect.Patches;

/// <summary>
/// 簡易カーニング (<c>SimpleKerningEffect.Effects.SimpleKerningEffect</c>) の条件スナップショット。
/// </summary>
public sealed record SimpleKerningFilterSnapshot(
    string Index,
    string Line,
    bool Odd,
    bool Even,
    bool Hiragana,
    bool Katakana,
    bool Kanji,
    bool Number,
    bool Alphabet,
    string Texts,
    string Regex);

/// <summary>
/// 簡易カーニングへのハード参照なしにリフレクション経由で対象文字条件を抽出し、
/// YMM4 の <see cref="IDWriteTextLayout"/> 用の UTF-16 <see cref="TextRange"/> を計算するヘルパー。
/// </summary>
public static class SimpleKerningMatcher
{
    public const string SimpleKerningTypeFullName = "SimpleKerningEffect.Effects.SimpleKerningEffect";

    private sealed class SimpleKerningAccessors
    {
        public PropertyInfo? Index { get; init; }
        public PropertyInfo? Line { get; init; }
        public PropertyInfo? Odd { get; init; }
        public PropertyInfo? Even { get; init; }
        public PropertyInfo? Hiragana { get; init; }
        public PropertyInfo? Katakana { get; init; }
        public PropertyInfo? Kanji { get; init; }
        public PropertyInfo? Number { get; init; }
        public PropertyInfo? Alphabet { get; init; }
        public PropertyInfo? Texts { get; init; }
        public PropertyInfo? Regex { get; init; }
        public PropertyInfo? Effects { get; init; }
    }

    private readonly record struct CharElement(
        int ElemIndex0Based,
        int LineNumber1Based,
        string Text,
        int FixedStart,
        int FixedLength);

    private static readonly ConcurrentDictionary<Type, SimpleKerningAccessors> AccessorCache = new();
    private static readonly Regex NumericTokenRegex = new(@"^(\^|)[0-9]{1,9}$", RegexOptions.Compiled);
    private static readonly Regex HyphenTokenRegex = new(@"^(\^|)[0-9]{1,9}-(\^|)[0-9]{1,9}$", RegexOptions.Compiled);
    private static readonly Regex CaretTokenRegex = new(@"^\^[0-9]{1,9}", RegexOptions.Compiled);

    public static bool IsSimpleKerningEffect(object? obj)
    {
        return obj != null && string.Equals(obj.GetType().FullName, SimpleKerningTypeFullName, StringComparison.Ordinal);
    }

    public static bool TryExtractFilterAndEffects(
        IVideoEffect effect,
        out SimpleKerningFilterSnapshot? filter,
        out IReadOnlyList<IVideoEffect> childEffects)
    {
        filter = null;
        childEffects = Array.Empty<IVideoEffect>();

        if (!IsSimpleKerningEffect(effect))
            return false;

        Type type = effect.GetType();
        SimpleKerningAccessors acc = AccessorCache.GetOrAdd(type, CreateAccessors);

        filter = new SimpleKerningFilterSnapshot(
            Index: acc.Index?.GetValue(effect) as string ?? string.Empty,
            Line: acc.Line?.GetValue(effect) as string ?? string.Empty,
            Odd: acc.Odd?.GetValue(effect) is bool odd && odd,
            Even: acc.Even?.GetValue(effect) is bool even && even,
            Hiragana: acc.Hiragana?.GetValue(effect) is bool hira && hira,
            Katakana: acc.Katakana?.GetValue(effect) is bool kata && kata,
            Kanji: acc.Kanji?.GetValue(effect) is bool kanji && kanji,
            Number: acc.Number?.GetValue(effect) is bool num && num,
            Alphabet: acc.Alphabet?.GetValue(effect) is bool alpha && alpha,
            Texts: acc.Texts?.GetValue(effect) as string ?? string.Empty,
            Regex: acc.Regex?.GetValue(effect) as string ?? string.Empty);

        if (acc.Effects?.GetValue(effect) is IEnumerable<IVideoEffect> effects)
        {
            childEffects = effects is IReadOnlyList<IVideoEffect> list ? list : [.. effects];
        }

        return true;
    }

    /// <summary>
    /// <paramref name="cleanText"/> と <paramref name="fixedText"/>（<c>\r\n</c> の前に <c>\u200B</c> が挿入されたレイアウト用文字列）から、
    /// <paramref name="filterChain"/> のすべてに一致する文字の <see cref="TextRange"/> リストを返します（連続範囲は結合）。
    /// </summary>
    public static List<TextRange> ComputeMatchedRanges(
        string cleanText,
        string fixedText,
        IReadOnlyList<SimpleKerningFilterSnapshot> filterChain)
    {
        var result = new List<TextRange>();
        if (string.IsNullOrEmpty(cleanText) || string.IsNullOrEmpty(fixedText) || filterChain.Count == 0)
            return result;

        var elements = BuildElements(cleanText, out string oneLineText, out int totalLines);
        if (elements.Count == 0)
            return result;

        int totalElems = elements.Count;
        int[] oneLineStarts = StringInfo.ParseCombiningCharacters(oneLineText);

        // フィルタチェーン内の各簡易カーニングについて、Texts / Regex マッチを事前計算
        var precomputedPerFilter = new bool[filterChain.Count][];
        for (int f = 0; f < filterChain.Count; f++)
        {
            precomputedPerFilter[f] = ComputeMatchFlags(filterChain[f], elements, oneLineText, oneLineStarts, totalElems, totalLines);
        }

        int rangeStart = -1;
        int rangeEnd = -1;

        for (int i = 0; i < totalElems; i++)
        {
            bool allMatched = true;
            for (int f = 0; f < filterChain.Count; f++)
            {
                if (!precomputedPerFilter[f][i])
                {
                    allMatched = false;
                    break;
                }
            }

            if (!allMatched)
                continue;

            CharElement elem = elements[i];
            if (elem.FixedStart + elem.FixedLength > fixedText.Length)
                continue;

            if (rangeStart < 0)
            {
                rangeStart = elem.FixedStart;
                rangeEnd = elem.FixedStart + elem.FixedLength;
            }
            else if (rangeEnd == elem.FixedStart)
            {
                rangeEnd = elem.FixedStart + elem.FixedLength;
            }
            else
            {
                result.Add(new TextRange(rangeStart, rangeEnd - rangeStart));
                rangeStart = elem.FixedStart;
                rangeEnd = elem.FixedStart + elem.FixedLength;
            }
        }

        if (rangeStart >= 0)
        {
            result.Add(new TextRange(rangeStart, rangeEnd - rangeStart));
        }

        return result;
    }

    private static List<CharElement> BuildElements(string cleanText, out string oneLineText, out int totalLines)
    {
        var elements = new List<CharElement>();
        var oneLineBuilder = new StringBuilder(cleanText.Length);

        int[] starts = StringInfo.ParseCombiningCharacters(cleanText);
        int fixedPos = 0;
        int lineNumber = 1;
        int elemIndex = 0;

        for (int s = 0; s < starts.Length; s++)
        {
            int cleanStart = starts[s];
            int cleanEnd = s + 1 < starts.Length ? starts[s + 1] : cleanText.Length;
            int cleanLen = cleanEnd - cleanStart;
            string piece = cleanText.Substring(cleanStart, cleanLen);

            if (piece == "\r\n")
            {
                // TextLayoutDescription: "\r\n" -> "\u200B\r\n"
                fixedPos += 3;
                lineNumber++;
                continue;
            }

            if (piece == "\r" || piece == "\n")
            {
                fixedPos += cleanLen;
                continue;
            }

            // 稀に結合文字列内に \r/\n が含まれる場合は除去後の文字列で合わせる
            string cleanPiece = piece.Replace("\r", string.Empty).Replace("\n", string.Empty);
            if (cleanPiece.Length > 0)
            {
                elements.Add(new CharElement(elemIndex, lineNumber, cleanPiece, fixedPos, cleanLen));
                oneLineBuilder.Append(cleanPiece);
                elemIndex++;
            }

            fixedPos += cleanLen;
        }

        oneLineText = oneLineBuilder.ToString();
        totalLines = lineNumber;
        return elements;
    }

    private static bool[] ComputeMatchFlags(
        SimpleKerningFilterSnapshot filter,
        List<CharElement> elements,
        string oneLineText,
        int[] oneLineStarts,
        int totalElems,
        int totalLines)
    {
        var matched = new bool[totalElems];

        // 1. 文字単位で判定可能なトグル・文字位置・行位置
        for (int i = 0; i < totalElems; i++)
        {
            CharElement elem = elements[i];
            int inputIndex1Based = elem.ElemIndex0Based + 1;
            string elemText = elem.Text;
            bool m = false;

            if (filter.Odd && !m)
                m = (inputIndex1Based % 2 == 1);

            if (filter.Even && !m)
                m = (inputIndex1Based % 2 == 0);

            if (filter.Hiragana && !m && elemText.Length == 1)
            {
                char c = elemText[0];
                m = ('\u3041' <= c && c <= '\u3096') || ('\u309D' <= c && c <= '\u309F') || c == 'ー';
            }

            if (filter.Katakana && !m && elemText.Length == 1)
            {
                char d = elemText[0];
                m = ('\u30A1' <= d && d <= '\u30FA') || ('\u30FD' <= d && d <= '\u30FF') || d == 'ー';
            }

            if (filter.Kanji && !m && elemText.Length == 1)
            {
                char e = elemText[0];
                m = ('\u4E00' <= e && e <= '\u9FFF') || ('\u3400' <= e && e <= '\u4DBF') || ('\uF900' <= e && e <= '\uFAFF');
            }

            if (filter.Number && !m && elemText.Length == 1)
                m = char.IsDigit(elemText[0]);

            if (filter.Alphabet && !m && elemText.Length == 1)
            {
                char g = elemText[0];
                m = ('a' <= g && g <= 'z') || ('A' <= g && g <= 'Z');
            }

            if (!m && !string.IsNullOrWhiteSpace(filter.Index))
                m = ContainsNum(filter.Index, inputIndex1Based, totalElems);

            if (!m && !string.IsNullOrWhiteSpace(filter.Line))
                m = ContainsNum(filter.Line, elem.LineNumber1Based, totalLines);

            matched[i] = m;
        }

        // 2. 対象文字 (Texts)
        if (!string.IsNullOrEmpty(filter.Texts))
        {
            string[] tokens = filter.Texts.Split([",", "\r\n"], StringSplitOptions.None);
            foreach (string token in tokens)
            {
                if (string.IsNullOrEmpty(token))
                    continue;

                int searchPos = 0;
                while ((searchPos = oneLineText.IndexOf(token, searchPos, StringComparison.Ordinal)) != -1)
                {
                    (int startElem, int endElem) = CodeUnitRangeToTextElementRange(oneLineStarts, searchPos, token.Length);
                    for (int idx = Math.Max(0, startElem); idx < Math.Min(totalElems, endElem); idx++)
                        matched[idx] = true;

                    searchPos += token.Length;
                }
            }
        }

        // 3. 正規表現 (Regex)
        if (!string.IsNullOrEmpty(filter.Regex))
        {
            try
            {
                MatchCollection matches = System.Text.RegularExpressions.Regex.Matches(oneLineText, filter.Regex);
                foreach (Match matchRegex in matches)
                {
                    if (matchRegex.Length <= 0)
                        continue;

                    (int startElem, int endElem) = CodeUnitRangeToTextElementRange(oneLineStarts, matchRegex.Index, matchRegex.Length);
                    for (int idx = Math.Max(0, startElem); idx < Math.Min(totalElems, endElem); idx++)
                        matched[idx] = true;
                }
            }
            catch
            {
                // 不正な正規表現は無視（簡易カーニング本体と同一挙動）
            }
        }

        return matched;
    }

    private static bool ContainsNum(string numbersExpression, int searchTarget, int length)
    {
        numbersExpression = numbersExpression.Replace(" ", string.Empty);
        if (string.IsNullOrEmpty(numbersExpression) || searchTarget > length)
            return false;

        bool match = false;
        string[] parts = numbersExpression.Split([",", "\r\n"], StringSplitOptions.None);

        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            bool isNumeric = NumericTokenRegex.IsMatch(part);
            bool isHyphen = HyphenTokenRegex.IsMatch(part);

            if (!isNumeric && !isHyphen && part != string.Empty)
            {
                return false;
            }

            if (isNumeric && TryInvertWithCaret(part, length, out int val))
            {
                if (val == searchTarget)
                    match = true;
            }
            else if (isHyphen)
            {
                string[] piece = part.Split('-');
                if (TryInvertWithCaret(piece[0], length, out int first) &&
                    TryInvertWithCaret(piece[1], length, out int second))
                {
                    if (first > second)
                        (first, second) = (second, first);
                    if (first <= searchTarget && searchTarget <= second)
                        match = true;
                }
            }
        }

        return match;
    }

    private static bool TryInvertWithCaret(string input, int length, out int result)
    {
        if (CaretTokenRegex.IsMatch(input))
        {
            if (int.TryParse(input.AsSpan(1), out int offset))
            {
                result = length - offset + 1;
                return true;
            }
            result = 0;
            return false;
        }

        return int.TryParse(input, out result);
    }

    private static (int StartElem, int EndElem) CodeUnitRangeToTextElementRange(int[] starts, int codeStart, int codeLength)
    {
        int startPos = Array.BinarySearch(starts, codeStart);
        int startElem = startPos >= 0 ? startPos : ~startPos - 1;

        int codeEnd = codeStart + codeLength;
        int endPos = Array.BinarySearch(starts, codeEnd);
        int endElem = endPos >= 0 ? endPos : ~endPos;

        return (startElem, endElem);
    }

    private static SimpleKerningAccessors CreateAccessors(Type type)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        return new SimpleKerningAccessors
        {
            Index = type.GetProperty("Index", flags),
            Line = type.GetProperty("Line", flags),
            Odd = type.GetProperty("Odd", flags),
            Even = type.GetProperty("Even", flags),
            Hiragana = type.GetProperty("Hiragana", flags),
            Katakana = type.GetProperty("Katakana", flags),
            Kanji = type.GetProperty("Kanji", flags),
            Number = type.GetProperty("Number", flags),
            Alphabet = type.GetProperty("Alphabet", flags),
            Texts = type.GetProperty("Texts", flags),
            Regex = type.GetProperty("Regex", flags),
            Effects = type.GetProperty("Effects", flags),
        };
    }
}
