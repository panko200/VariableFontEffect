using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SharpGen.Runtime;
using Vortice.DirectWrite;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Settings;

namespace VariableFontEffect.DirectWrite;

/// <summary>
/// DirectWrite (<see cref="IDWriteFactory6"/>) を用いてシステムおよび任意フォントファイルの
/// バリアブルフォント情報を検出・キャッシュするサービス。
/// </summary>
public static class VariableFontService
{
    private sealed class FamilyAccumulator
    {
        public string TypographicFamilyName { get; }
        public string DisplayName { get; set; }
        public HashSet<string> Aliases { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<VariableAxisMetadata> Axes { get; } = [];
        public Dictionary<string, int> AxisIndexByTag { get; } = new(StringComparer.Ordinal);
        public bool HasNormalFaceDefaults { get; set; }
        public List<VariableFontNamedInstance> NamedInstances { get; } = [];
        public HashSet<string> InstanceNames { get; } = new(StringComparer.OrdinalIgnoreCase);

        public FamilyAccumulator(string typographicFamilyName, string displayName)
        {
            TypographicFamilyName = typographicFamilyName;
            DisplayName = displayName;
        }
    }

    private sealed record CachedFileEntry(DateTime LastWriteUtc, VariableFontInfo? Info);
    private sealed record CachedCollectionEntry(DateTime LastWriteUtc, IDWriteFontCollection2 Collection);

    private static readonly object SyncLock = new();
    private static List<VariableFontInfo>? _systemVariableFonts;
    private static Dictionary<string, VariableFontInfo>? _systemAliasLookup;

    private static readonly Dictionary<string, CachedFileEntry> _fileInfoCache = new(StringComparer.OrdinalIgnoreCase);

    // キャッシュされた IDWriteFontCollection2 の寿命中、生成元 Factory6 を保持する
    private static IDWriteFactory6? _collectionFactory;
    private static IDWriteFontCollection2? _systemTypographicCollection;
    private static IDWriteFontCollection2? _systemWssCollection;
    private static readonly Dictionary<string, CachedCollectionEntry> _collectionCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Windows にインストールされている全バリアブルフォントの一覧を取得します。
    /// </summary>
    public static IReadOnlyList<VariableFontInfo> GetSystemVariableFonts(bool forceRefresh = false)
    {
        lock (SyncLock)
        {
            if (!forceRefresh && _systemVariableFonts != null)
                return _systemVariableFonts;

            List<VariableFontInfo> result = ScanSystemVariableFonts();
            _systemVariableFonts = result;
            _systemAliasLookup = BuildAliasLookup(result);
            return _systemVariableFonts;
        }
    }

    /// <summary>
    /// YMM4 のフォント名またはタイポグラフィファミリー名からインストール済みバリアブルフォントを検索します。
    /// </summary>
    public static VariableFontInfo? FindSystemVariableFont(string? ymmFontName)
    {
        if (string.IsNullOrWhiteSpace(ymmFontName))
            return null;

        Dictionary<string, VariableFontInfo> lookup;
        lock (SyncLock)
        {
            if (_systemVariableFonts == null || _systemAliasLookup == null)
            {
                List<VariableFontInfo> scanned = ScanSystemVariableFonts();
                _systemVariableFonts = scanned;
                _systemAliasLookup = BuildAliasLookup(scanned);
            }
            lookup = _systemAliasLookup;
        }

        string trimmed = ymmFontName.Trim();
        if (lookup.TryGetValue(trimmed, out VariableFontInfo? directMatch))
            return directMatch;

        // YMM4 の FontSettings から CanonicalFontName（WSS ファミリー名等）を逆引きして再検索
        try
        {
            FontSettings? fontSettings = SettingsBase<FontSettings>.Default;
            if (fontSettings != null)
            {
                Font? ymmFont = fontSettings.SystemFonts
                    .Concat(fontSettings.CustomFonts)
                    .FirstOrDefault(f => string.Equals(f.FontName, trimmed, StringComparison.OrdinalIgnoreCase)
                                      || string.Equals(f.ExoFontName, trimmed, StringComparison.OrdinalIgnoreCase));
                if (ymmFont != null && !string.IsNullOrWhiteSpace(ymmFont.CanonicalFontName))
                {
                    if (lookup.TryGetValue(ymmFont.CanonicalFontName.Trim(), out VariableFontInfo? canonicalMatch))
                        return canonicalMatch;
                }
            }
        }
        catch
        {
            // テスト環境等で SettingsBase が未初期化でも無視
        }

        return null;
    }

    /// <summary>
    /// 指定されたフォントファイル (.ttf / .otf / .ttc / .otc) のバリアブルフォント情報を取得します。
    /// </summary>
    public static VariableFontInfo? GetFontFileVariableFont(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return null;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(filePath);
            if (!File.Exists(fullPath))
                return null;
        }
        catch
        {
            return null;
        }

        DateTime lastWriteUtc = File.GetLastWriteTimeUtc(fullPath);

        lock (SyncLock)
        {
            if (_fileInfoCache.TryGetValue(fullPath, out CachedFileEntry? cached) &&
                cached.LastWriteUtc == lastWriteUtc)
            {
                return cached.Info;
            }
        }

        VariableFontInfo? loaded = LoadVariableFontFromFile(fullPath);

        lock (SyncLock)
        {
            _fileInfoCache[fullPath] = new CachedFileEntry(lastWriteUtc, loaded);
        }

        return loaded;
    }

    /// <summary>
    /// 指定されたフォントファイルから <see cref="IDWriteFontCollection2"/> を取得（またはキャッシュ生成）します。
    /// 返されたインスタンスはキャッシュ管理されるため呼び出し側で Dispose しないでください。
    /// </summary>
    public static IDWriteFontCollection2? GetOrCreateCustomFontCollection(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return null;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(filePath);
            if (!File.Exists(fullPath))
                return null;
        }
        catch
        {
            return null;
        }

        DateTime lastWriteUtc = File.GetLastWriteTimeUtc(fullPath);

        lock (SyncLock)
        {
            if (_collectionCache.TryGetValue(fullPath, out CachedCollectionEntry? cached) &&
                cached.LastWriteUtc == lastWriteUtc)
            {
                return cached.Collection;
            }

            try
            {
                _collectionFactory ??= DWrite.DWriteCreateFactory<IDWriteFactory6>();
                using IDWriteFontSetBuilder2 builder = _collectionFactory.CreateFontSetBuilder();
                builder.AddFontFile(fullPath);
                using IDWriteFontSet fontSet = builder.CreateFontSet();
                IDWriteFontCollection2 collection = _collectionFactory.CreateFontCollectionFromFontSet(
                    fontSet,
                    FontFamilyModel.Typographic);

                if (_collectionCache.TryGetValue(fullPath, out CachedCollectionEntry? oldEntry))
                {
                    oldEntry.Collection.Dispose();
                }
                _collectionCache[fullPath] = new CachedCollectionEntry(lastWriteUtc, collection);
                return collection;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Typographic モデル（バリアブルフォントのファミリー名解決用）でシステムフォントコレクションを取得します。
    /// 返されたインスタンスはキャッシュ管理されるため呼び出し側で Dispose しないでください。
    /// </summary>
    public static IDWriteFontCollection2? GetSystemTypographicFontCollection()
    {
        lock (SyncLock)
        {
            if (_systemTypographicCollection != null)
                return _systemTypographicCollection;

            try
            {
                _collectionFactory ??= DWrite.DWriteCreateFactory<IDWriteFactory6>();
                _systemTypographicCollection = _collectionFactory.GetSystemFontCollection(
                    (RawBool)false,
                    FontFamilyModel.Typographic);
                return _systemTypographicCollection;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Weight-Stretch-Style (WSS) モデルでシステムフォントコレクションを取得します。
    /// 返されたインスタンスはキャッシュ管理されるため呼び出し側で Dispose しないでください。
    /// </summary>
    public static IDWriteFontCollection? GetSystemWssFontCollection()
    {
        lock (SyncLock)
        {
            if (_systemWssCollection != null)
                return _systemWssCollection;

            try
            {
                _collectionFactory ??= DWrite.DWriteCreateFactory<IDWriteFactory6>();
                _systemWssCollection = _collectionFactory.GetSystemFontCollection(
                    (RawBool)false,
                    FontFamilyModel.WeightStretchStyle);
                return _systemWssCollection;
            }
            catch
            {
                return null;
            }
        }
    }

    private static List<VariableFontInfo> ScanSystemVariableFonts()
    {
        var families = new Dictionary<string, FamilyAccumulator>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using IDWriteFactory6 factory6 = DWrite.DWriteCreateFactory<IDWriteFactory6>();
            using IDWriteFontSet1 fontSet = factory6.GetSystemFontSet((RawBool)false);
            ExtractFromFontSet(fontSet, customFilePath: null, includeStaticFallback: false, families);
        }
        catch
        {
            // DirectWrite 非対応環境等の例外は空リスト扱い
        }

        return FinalizeFamilies(families, customFilePath: null);
    }

    private static VariableFontInfo? LoadVariableFontFromFile(string fullPath)
    {
        try
        {
            using IDWriteFactory6 factory6 = DWrite.DWriteCreateFactory<IDWriteFactory6>();
            using IDWriteFontSetBuilder2 builder = factory6.CreateFontSetBuilder();
            builder.AddFontFile(fullPath);
            using IDWriteFontSet rawSet = builder.CreateFontSet();
            using IDWriteFontSet1 fontSet = rawSet.QueryInterface<IDWriteFontSet1>();

            var families = new Dictionary<string, FamilyAccumulator>(StringComparer.OrdinalIgnoreCase);
            ExtractFromFontSet(fontSet, customFilePath: fullPath, includeStaticFallback: true, families);

            List<VariableFontInfo> list = FinalizeFamilies(families, customFilePath: fullPath);
            // 可変軸のあるファミリーを優先し、なければ先頭ファミリー（静的フォント）を返す
            return list.FirstOrDefault(f => f.HasVariableAxes) ?? list.FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static void ExtractFromFontSet(
        IDWriteFontSet1 fontSet,
        string? customFilePath,
        bool includeStaticFallback,
        Dictionary<string, FamilyAccumulator> families)
    {
        int fontCount = fontSet.FontCount;
        for (int i = 0; i < fontCount; i++)
        {
            IDWriteFontResource? resource = null;
            IDWriteFontFace5? fontFace = null;
            try
            {
                resource = fontSet.CreateFontResource(i);
                bool hasVariations = (bool)resource.HasVariations();
                if (!hasVariations && !includeStaticFallback)
                    continue;

                fontFace = fontSet.CreateFontFace(i);
                ExtractFontFaceIntoFamilies(resource, fontFace, hasVariations, families);
            }
            catch
            {
                // 壊れたフォントやリモート未ダウンロードフォントはスキップ
            }
            finally
            {
                fontFace?.Dispose();
                resource?.Dispose();
            }
        }
    }

    private static void ExtractFontFaceIntoFamilies(
        IDWriteFontResource resource,
        IDWriteFontFace5 fontFace,
        bool hasVariations,
        Dictionary<string, FamilyAccumulator> families)
    {
        IDWriteFontFace6? face6 = null;
        try
        {
            face6 = fontFace.QueryInterface<IDWriteFontFace6>();
        }
        catch
        {
            // Windows 10 古いビルド等で IDWriteFontFace6 非対応の場合
        }

        try
        {
            string? canonicalTypoName = null;
            string? localizedDisplayName = null;
            var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (face6 != null)
            {
                using IDWriteLocalizedStrings typoFamilyNames = face6.GetFamilyNames(FontFamilyModel.Typographic);
                if (typoFamilyNames.Count > 0)
                {
                    if ((bool)typoFamilyNames.FindLocaleName("en-us", out int enIdx))
                        canonicalTypoName = typoFamilyNames.GetString(enIdx);

                    FontAxisTagHelper.TryGetLocalizedString(typoFamilyNames, out localizedDisplayName);
                    canonicalTypoName ??= localizedDisplayName;

                    foreach (string s in FontAxisTagHelper.EnumerateStrings(typoFamilyNames))
                        aliases.Add(s);
                }
            }

            using IDWriteLocalizedStrings wssFamilyNames = fontFace.FamilyNames;
            string? wssLocalized = null;
            FontAxisTagHelper.TryGetLocalizedString(wssFamilyNames, out wssLocalized);
            foreach (string s in FontAxisTagHelper.EnumerateStrings(wssFamilyNames))
                aliases.Add(s);

            using IDWriteLocalizedStrings wssFaceNames = fontFace.FaceNames;
            string? wssFaceName = null;
            FontAxisTagHelper.TryGetLocalizedString(wssFaceNames, out wssFaceName);

            try
            {
                fontFace.GetInformationalStrings(InformationalStringId.Win32FamilyNames, out IDWriteLocalizedStrings? win32Names, out RawBool exists);
                using (win32Names)
                {
                    if ((bool)exists && win32Names != null)
                    {
                        foreach (string s in FontAxisTagHelper.EnumerateStrings(win32Names))
                            aliases.Add(s);
                    }
                }
            }
            catch
            {
                // 無視
            }

            if (!string.IsNullOrWhiteSpace(wssLocalized) && !string.IsNullOrWhiteSpace(wssFaceName))
                aliases.Add($"{wssLocalized} {wssFaceName}");

            string? familyKey = canonicalTypoName ?? wssLocalized ?? aliases.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(familyKey))
                return;

            string displayName = localizedDisplayName ?? wssLocalized ?? familyKey;

            if (!families.TryGetValue(familyKey, out FamilyAccumulator? acc))
            {
                acc = new FamilyAccumulator(familyKey, displayName);
                families.Add(familyKey, acc);
            }
            else if (string.Equals(acc.DisplayName, acc.TypographicFamilyName, StringComparison.Ordinal) &&
                     !string.Equals(displayName, familyKey, StringComparison.Ordinal))
            {
                acc.DisplayName = displayName;
            }

            foreach (string alias in aliases)
                acc.Aliases.Add(alias);

            if (!hasVariations)
                return;

            List<VariableAxisMetadata> axes = ExtractVisibleVariableAxes(resource);
            if (axes.Count == 0)
                return;

            bool isNormalFace = fontFace.Style == Vortice.DirectWrite.FontStyle.Normal && fontFace.Weight == Vortice.DirectWrite.FontWeight.Normal;
            if (acc.Axes.Count == 0)
            {
                foreach (VariableAxisMetadata axis in axes)
                {
                    acc.AxisIndexByTag[axis.Tag] = acc.Axes.Count;
                    acc.Axes.Add(axis);
                }
                acc.HasNormalFaceDefaults = isNormalFace;
            }
            else if (isNormalFace && !acc.HasNormalFaceDefaults)
            {
                // 既存の軸順を保ちつつ、通常ウェイト側のデフォルト値を優先更新
                foreach (VariableAxisMetadata axis in axes)
                {
                    if (acc.AxisIndexByTag.TryGetValue(axis.Tag, out int idx))
                    {
                        acc.Axes[idx] = axis;
                    }
                    else
                    {
                        acc.AxisIndexByTag[axis.Tag] = acc.Axes.Count;
                        acc.Axes.Add(axis);
                    }
                }
                acc.HasNormalFaceDefaults = true;
            }

            // 名前付きインスタンス抽出
            string? instanceName = null;
            if (face6 != null)
            {
                try
                {
                    using IDWriteLocalizedStrings typoFaceNames = face6.GetFaceNames(FontFamilyModel.Typographic);
                    FontAxisTagHelper.TryGetLocalizedString(typoFaceNames, out instanceName);
                }
                catch
                {
                    // 無視
                }
            }
            instanceName ??= wssFaceName;

            if (!string.IsNullOrWhiteSpace(instanceName) && acc.InstanceNames.Add(instanceName))
            {
                int valCount = fontFace.FontAxisValueCount;
                if (valCount > 0)
                {
                    var faceValues = new FontAxisValue[valCount];
                    fontFace.GetFontAxisValues(faceValues, valCount);

                    var valueMap = new Dictionary<string, float>(StringComparer.Ordinal);
                    foreach (FontAxisValue fv in faceValues)
                    {
                        string tagStr = FontAxisTagHelper.TagToString(fv.AxisTag);
                        valueMap[tagStr] = fv.Value;
                    }

                    var instanceAxes = new List<(string Tag, float Value)>(acc.Axes.Count);
                    foreach (VariableAxisMetadata axis in acc.Axes)
                    {
                        float val = valueMap.TryGetValue(axis.Tag, out float v) ? v : axis.DefaultValue;
                        instanceAxes.Add((axis.Tag, val));
                    }

                    acc.NamedInstances.Add(new VariableFontNamedInstance(instanceName, instanceAxes));
                }
            }
        }
        finally
        {
            face6?.Dispose();
        }
    }

    private static List<VariableAxisMetadata> ExtractVisibleVariableAxes(IDWriteFontResource resource)
    {
        var result = new List<VariableAxisMetadata>();
        int axisCount = resource.FontAxisCount;
        if (axisCount <= 0)
            return result;

        var ranges = new FontAxisRange[axisCount];
        var defaults = new FontAxisValue[axisCount];
        resource.GetFontAxisRanges(ranges, axisCount);
        resource.GetDefaultFontAxisValues(defaults, axisCount);

        for (int a = 0; a < axisCount; a++)
        {
            FontAxisAttributes attrs = resource.GetFontAxisAttributes(a);
            if ((attrs & FontAxisAttributes.Variable) == 0)
                continue;

            bool isHidden = (attrs & FontAxisAttributes.Hidden) != 0;
            if (isHidden)
                continue;

            FontAxisRange range = ranges[a];
            if (range.MinValue >= range.MaxValue)
                continue;

            FontAxisTag rawTag = range.AxisTag;
            string tagStr = FontAxisTagHelper.TagToString(rawTag);

            string? localizedAxisName = null;
            try
            {
                using IDWriteLocalizedStrings axisNames = resource.GetAxisNames(a);
                FontAxisTagHelper.TryGetLocalizedString(axisNames, out localizedAxisName);
            }
            catch
            {
                // 無視
            }

            float defaultVal = defaults[a].AxisTag == rawTag
                ? defaults[a].Value
                : Math.Clamp(0f, range.MinValue, range.MaxValue);
            defaultVal = Math.Clamp(defaultVal, range.MinValue, range.MaxValue);

            string displayName = FontAxisTagHelper.GetFriendlyAxisName(tagStr, localizedAxisName);
            result.Add(new VariableAxisMetadata(
                tagStr,
                rawTag,
                displayName,
                range.MinValue,
                range.MaxValue,
                defaultVal,
                IsHidden: false));
        }

        return result;
    }

    private static List<VariableFontInfo> FinalizeFamilies(
        Dictionary<string, FamilyAccumulator> families,
        string? customFilePath)
    {
        return families.Values
            .OrderBy(f => f.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(f => new VariableFontInfo(
                f.TypographicFamilyName,
                f.DisplayName,
                f.Aliases.ToArray(),
                f.Axes.ToArray(),
                f.NamedInstances.ToArray(),
                customFilePath))
            .ToList();
    }

    private static Dictionary<string, VariableFontInfo> BuildAliasLookup(List<VariableFontInfo> infos)
    {
        var dict = new Dictionary<string, VariableFontInfo>(StringComparer.OrdinalIgnoreCase);

        // 先に typographic / display name を登録
        foreach (VariableFontInfo info in infos)
        {
            dict.TryAdd(info.TypographicFamilyName, info);
            dict.TryAdd(info.DisplayName, info);
        }

        // 続けてエイリアスを登録（既に別ファミリーの正規名として使われている場合は上書きしない）
        foreach (VariableFontInfo info in infos)
        {
            foreach (string alias in info.Aliases)
            {
                if (!string.IsNullOrWhiteSpace(alias))
                    dict.TryAdd(alias, info);
            }
        }

        return dict;
    }
}
