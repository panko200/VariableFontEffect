using System;
using System.Collections.Generic;
using System.Globalization;
using Vortice.DirectWrite;

namespace VariableFontEffect.DirectWrite;

/// <summary>
/// DirectWrite / OpenType のバリアブルフォント軸タグおよびローカライズ文字列の変換ヘルパー。
/// </summary>
public static class FontAxisTagHelper
{
    private static readonly Dictionary<string, string> KnownAxisJapaneseNames = new(StringComparer.Ordinal)
    {
        ["wght"] = "太さ",
        ["wdth"] = "字幅",
        ["slnt"] = "傾き",
        ["ital"] = "イタリック",
        ["opsz"] = "オプティカルサイズ",
        ["GRAD"] = "グレード",
        ["CASL"] = "カジュアル",
        ["CRSV"] = "筆記体",
        ["MONO"] = "等幅",
        ["SOFT"] = "柔らかさ",
        ["WONK"] = "個性",
        ["FILL"] = "塗りつぶし",
        ["ROND"] = "丸み",
        ["XOPQ"] = "横画の太さ",
        ["YOPQ"] = "縦画の太さ",
        ["XTRA"] = "余白幅",
        ["YTLC"] = "小文字高さ",
        ["YTUC"] = "大文字高さ",
        ["YTAS"] = "アセンダ高さ",
        ["YTDE"] = "ディセンダ深さ",
        ["YTFI"] = "数字高さ",
    };

    /// <summary>
    /// <see cref="FontAxisTag"/>（リトルエンディアン 4バイト整数）を 4文字の ASCII タグ文字列へ変換します。
    /// </summary>
    public static string TagToString(FontAxisTag tag)
    {
        uint raw = unchecked((uint)tag);
        Span<char> chars = stackalloc char[4];
        chars[0] = (char)(raw & 0xFF);
        chars[1] = (char)((raw >> 8) & 0xFF);
        chars[2] = (char)((raw >> 16) & 0xFF);
        chars[3] = (char)((raw >> 24) & 0xFF);
        return new string(chars);
    }

    /// <summary>
    /// 4文字（未満の場合は空白パディング）のタグ文字列を <see cref="FontAxisTag"/> へ変換します。
    /// </summary>
    public static FontAxisTag StringToTag(string? tag)
    {
        if (string.IsNullOrEmpty(tag))
            return default;

        Span<byte> bytes = stackalloc byte[4] { (byte)' ', (byte)' ', (byte)' ', (byte)' ' };
        int len = Math.Min(4, tag.Length);
        for (int i = 0; i < len; i++)
        {
            bytes[i] = (byte)(tag[i] & 0xFF);
        }

        uint raw = (uint)bytes[0]
            | ((uint)bytes[1] << 8)
            | ((uint)bytes[2] << 16)
            | ((uint)bytes[3] << 24);
        return unchecked((FontAxisTag)raw);
    }

    /// <summary>
    /// タグとフォント側のローカライズ名から UI 表示用の軸名を構築します。
    /// </summary>
    public static string GetFriendlyAxisName(string tag, string? localizedName)
    {
        if (KnownAxisJapaneseNames.TryGetValue(tag, out string? jpName))
            return $"{jpName} ({tag})";

        if (!string.IsNullOrWhiteSpace(localizedName) &&
            !string.Equals(localizedName.Trim(), tag, StringComparison.OrdinalIgnoreCase))
        {
            return $"{localizedName.Trim()} ({tag})";
        }

        return tag;
    }

    /// <summary>
    /// 軸の最小値・最大値に応じて適切なスライダー表示書式とステップ幅を返します。
    /// </summary>
    public static (string StringFormat, double Delta) GetSliderFormatting(double min, double max)
    {
        double range = Math.Abs(max - min);
        if (range <= 2.0)
            return ("F2", 0.01);
        if (range <= 100.0)
            return ("F1", 0.1);
        return ("F1", 1.0);
    }

    /// <summary>
    /// <see cref="IDWriteLocalizedStrings"/> から現在のカルチャ・日本語・英語・先頭の順で文字列を取得します。
    /// </summary>
    public static bool TryGetLocalizedString(IDWriteLocalizedStrings? strings, out string? result)
    {
        result = null;
        if (strings == null)
            return false;

        int count = strings.Count;
        if (count <= 0)
            return false;

        string[] locales =
        [
            CultureInfo.CurrentUICulture.Name,
            "ja-jp",
            "en-us"
        ];

        foreach (string locale in locales)
        {
            if (string.IsNullOrWhiteSpace(locale))
                continue;
            try
            {
                if ((bool)strings.FindLocaleName(locale, out int index))
                {
                    string value = strings.GetString(index);
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        result = value;
                        return true;
                    }
                }
            }
            catch
            {
                // ロケール検索に失敗した場合は次の候補を試す
            }
        }

        try
        {
            string first = strings.GetString(0);
            if (!string.IsNullOrWhiteSpace(first))
            {
                result = first;
                return true;
            }
        }
        catch
        {
            // 無視
        }

        return false;
    }

    /// <summary>
    /// <see cref="IDWriteLocalizedStrings"/> に含まれるすべての文字列を列挙します。
    /// </summary>
    public static IEnumerable<string> EnumerateStrings(IDWriteLocalizedStrings? strings)
    {
        if (strings == null)
            yield break;

        int count;
        try
        {
            count = strings.Count;
        }
        catch
        {
            yield break;
        }

        for (int i = 0; i < count; i++)
        {
            string? s = null;
            try
            {
                s = strings.GetString(i);
            }
            catch
            {
                // 無視
            }

            if (!string.IsNullOrWhiteSpace(s))
                yield return s;
        }
    }
}
