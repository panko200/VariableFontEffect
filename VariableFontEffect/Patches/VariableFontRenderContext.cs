using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using SharpGen.Runtime;
using VariableFontEffect.DirectWrite;
using Vortice.DirectWrite;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project.Items;
using YukkuriMovieMaker.Settings;
using DWriteFontStretch = Vortice.DirectWrite.FontStretch;
using DWriteFontStyle = Vortice.DirectWrite.FontStyle;
using DWriteFontWeight = Vortice.DirectWrite.FontWeight;
using YmmFontSettings = YukkuriMovieMaker.Settings.FontSettings;
using YmmFontWeight = YukkuriMovieMaker.Settings.FontWeight;

namespace VariableFontEffect.Patches;

/// <summary>
/// 描画スレッド単位でバリアブルフォントの評価状態を共有するコンテキスト。
/// </summary>
internal static class VariableFontRenderContext
{
    [ThreadStatic]
    public static IReadOnlyList<TimeSourceAndEffectPairLike>? CurrentParentEffects;

    [ThreadStatic]
    public static VariableFontEvalState? CurrentActiveState;

    [ThreadStatic]
    public static object? CurrentSourceInstance;
}

internal readonly record struct TimeSourceAndEffectPairLike(
    IItem TimeSource,
    object EffectItem);

/// <summary>
/// 解決済みバリアブルフォント＋評価済み軸パラメータ一式。
/// </summary>
internal sealed class VariableFontFontSpec : IEquatable<VariableFontFontSpec>
{
    public string TypographicFamilyName { get; }
    public string? CustomFontFilePath { get; }
    public FontAxisValue[] EffectiveAxes { get; }
    public bool HasOpszAxis { get; }
    public bool IsBold { get; }
    public bool IsItalic { get; }
    public bool ApplyToRuby { get; }
    public bool OverrideDecorationsFont { get; }

    public VariableFontFontSpec(
        string typographicFamilyName,
        string? customFontFilePath,
        FontAxisValue[] axisValues,
        bool hasOpszAxis,
        bool isBold,
        bool isItalic,
        bool applyToRuby,
        bool overrideDecorationsFont)
    {
        TypographicFamilyName = typographicFamilyName;
        CustomFontFilePath = customFontFilePath;
        HasOpszAxis = hasOpszAxis;
        IsBold = isBold;
        IsItalic = isItalic;
        ApplyToRuby = applyToRuby;
        OverrideDecorationsFont = overrideDecorationsFont;

        EffectiveAxes = BuildEffectiveAxes(axisValues, isBold, isItalic);
    }

    private static FontAxisValue[] BuildEffectiveAxes(FontAxisValue[] sourceAxes, bool isBold, bool isItalic)
    {
        bool hasWeight = false;
        bool hasItalicOrSlant = false;
        foreach (FontAxisValue av in sourceAxes)
        {
            if (av.AxisTag == FontAxisTag.Weight)
                hasWeight = true;
            else if (av.AxisTag == FontAxisTag.Italic || av.AxisTag == FontAxisTag.Slant)
                hasItalicOrSlant = true;
        }

        int extra = (isBold && !hasWeight ? 1 : 0) + (isItalic && !hasItalicOrSlant ? 1 : 0);
        if (extra == 0)
            return sourceAxes;

        var result = new FontAxisValue[sourceAxes.Length + extra];
        Array.Copy(sourceAxes, result, sourceAxes.Length);
        int idx = sourceAxes.Length;
        if (isBold && !hasWeight)
            result[idx++] = new FontAxisValue { AxisTag = FontAxisTag.Weight, Value = 700f };
        if (isItalic && !hasItalicOrSlant)
            result[idx] = new FontAxisValue { AxisTag = FontAxisTag.Italic, Value = 1f };
        return result;
    }

    public bool Equals(VariableFontFontSpec? other)
    {
        if (ReferenceEquals(this, other))
            return true;
        if (other is null)
            return false;

        if (!string.Equals(TypographicFamilyName, other.TypographicFamilyName, StringComparison.Ordinal) ||
            !string.Equals(CustomFontFilePath, other.CustomFontFilePath, StringComparison.OrdinalIgnoreCase) ||
            HasOpszAxis != other.HasOpszAxis ||
            IsBold != other.IsBold ||
            IsItalic != other.IsItalic ||
            ApplyToRuby != other.ApplyToRuby ||
            OverrideDecorationsFont != other.OverrideDecorationsFont ||
            EffectiveAxes.Length != other.EffectiveAxes.Length)
        {
            return false;
        }

        for (int i = 0; i < EffectiveAxes.Length; i++)
        {
            if (EffectiveAxes[i].AxisTag != other.EffectiveAxes[i].AxisTag ||
                Math.Abs(EffectiveAxes[i].Value - other.EffectiveAxes[i].Value) > 1e-4f)
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as VariableFontFontSpec);

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(TypographicFamilyName, StringComparer.Ordinal);
        hc.Add(CustomFontFilePath, StringComparer.OrdinalIgnoreCase);
        hc.Add(HasOpszAxis);
        hc.Add(IsBold);
        hc.Add(IsItalic);
        hc.Add(ApplyToRuby);
        hc.Add(OverrideDecorationsFont);
        hc.Add(EffectiveAxes.Length);
        return hc.ToHashCode();
    }
}

/// <summary>
/// 簡易カーニング内の対象文字ルール（フィルタチェーン + 適用するバリアブルフォント仕様）。
/// </summary>
internal sealed class KerningVariableRule(
    IReadOnlyList<SimpleKerningFilterSnapshot> filterChain,
    VariableFontFontSpec fontSpec) : IEquatable<KerningVariableRule>
{
    public IReadOnlyList<SimpleKerningFilterSnapshot> FilterChain { get; } = filterChain;
    public VariableFontFontSpec FontSpec { get; } = fontSpec;

    public bool Equals(KerningVariableRule? other)
    {
        if (ReferenceEquals(this, other))
            return true;
        if (other is null)
            return false;

        if (!FontSpec.Equals(other.FontSpec) || FilterChain.Count != other.FilterChain.Count)
            return false;

        for (int i = 0; i < FilterChain.Count; i++)
        {
            if (!FilterChain[i].Equals(other.FilterChain[i]))
                return false;
        }

        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as KerningVariableRule);

    public override int GetHashCode() => HashCode.Combine(FilterChain.Count, FontSpec);
}

/// <summary>
/// あるフレームにおけるバリアブルフォント評価結果（単体全体適用 + 簡易カーニング連携ルール群）。
/// </summary>
internal sealed class VariableFontEvalState : IEquatable<VariableFontEvalState>
{
    public VariableFontFontSpec? BaseSpec { get; }
    public IReadOnlyList<KerningVariableRule> KerningRules { get; }
    public double FontSize { get; }
    public BasePoint BasePoint { get; }
    public string BaseItemFontName { get; }

    public bool AnyHasOpszAxis =>
        (BaseSpec?.HasOpszAxis ?? false) || KerningRules.Any(r => r.FontSpec.HasOpszAxis);

    public VariableFontEvalState(
        VariableFontFontSpec? baseSpec,
        IReadOnlyList<KerningVariableRule> kerningRules,
        double fontSize,
        BasePoint basePoint,
        string baseItemFontName)
    {
        BaseSpec = baseSpec;
        KerningRules = kerningRules;
        FontSize = fontSize;
        BasePoint = basePoint;
        BaseItemFontName = baseItemFontName;
    }

    public IDWriteTextFormat CreateTextFormat(IDWriteFactory factory)
    {
        if (BaseSpec == null)
            throw new InvalidOperationException("BaseSpec is required to create IDWriteTextFormat3.");

        using IDWriteFactory6 factory6 = factory.QueryInterface<IDWriteFactory6>();
        using IDWriteFontCollection2? customCollection = !string.IsNullOrWhiteSpace(BaseSpec.CustomFontFilePath)
            ? VariableFontService.CreateCustomFontCollection(factory6, BaseSpec.CustomFontFilePath)
            : null;

        IDWriteTextFormat3 textFormat = factory6.CreateTextFormat(
            BaseSpec.TypographicFamilyName,
            customCollection,
            BaseSpec.EffectiveAxes,
            BaseSpec.EffectiveAxes.Length,
            (float)Math.Max(1.0, FontSize),
            CultureInfo.CurrentUICulture.Name);
        try
        {
            textFormat.AutomaticFontAxes = BaseSpec.HasOpszAxis ? AutomaticFontAxes.None : AutomaticFontAxes.OpticalSize;
            textFormat.WordWrapping = WordWrapping.NoWrap;
            ApplyAlignmentAndDirection(textFormat, BasePoint);
            return textFormat;
        }
        catch
        {
            textFormat.Dispose();
            throw;
        }
    }

    public PointF? ApplyToTextLayout(
        IDWriteFactory? factory,
        IDWriteTextLayout textLayout,
        IDWriteTextFormat textFormat,
        string cleanText,
        string fixedText,
        double lineHeight,
        IReadOnlyList<TextDecoration>? decorations)
    {
        if (string.IsNullOrEmpty(fixedText))
            return null;

        using IDWriteFactory6 factory6 = factory != null
            ? factory.QueryInterface<IDWriteFactory6>()
            : DWrite.DWriteCreateFactory<IDWriteFactory6>();

        IDWriteFontCollection2? systemTypoCollection = null;
        var customCollections = new Dictionary<string, IDWriteFontCollection2>(StringComparer.OrdinalIgnoreCase);

        IDWriteFontCollection? ResolveCollection(string? customFilePath)
        {
            if (!string.IsNullOrWhiteSpace(customFilePath))
            {
                if (!customCollections.TryGetValue(customFilePath, out IDWriteFontCollection2? cached))
                {
                    cached = VariableFontService.CreateCustomFontCollection(factory6, customFilePath);
                    if (cached == null)
                        return null;
                    customCollections[customFilePath] = cached;
                }
                return cached;
            }

            try
            {
                return systemTypoCollection ??= factory6.GetSystemFontCollection(
                    (RawBool)false,
                    FontFamilyModel.Typographic);
            }
            catch
            {
                return null;
            }
        }

        try
        {
            using IDWriteTextLayout4 layout4 = textLayout.QueryInterface<IDWriteTextLayout4>();

            // 1. 単体（全体適用）のバリアブルフォント適用
            if (BaseSpec != null)
            {
                var fullRange = new TextRange(0, fixedText.Length);

                textLayout.SetFontWeight(BaseSpec.IsBold ? DWriteFontWeight.Bold : DWriteFontWeight.Normal, fullRange);
                textLayout.SetFontStyle(BaseSpec.IsItalic ? DWriteFontStyle.Italic : DWriteFontStyle.Normal, fullRange);
                textLayout.SetFontStretch(DWriteFontStretch.Normal, fullRange);

                IDWriteFontCollection? baseCollection = ResolveCollection(BaseSpec.CustomFontFilePath);
                if (baseCollection != null)
                    textLayout.SetFontCollection(baseCollection, fullRange);

                textLayout.SetFontFamilyName(BaseSpec.TypographicFamilyName, fullRange);
                layout4.SetFontAxisValues(BaseSpec.EffectiveAxes, BaseSpec.EffectiveAxes.Length, fullRange);

                // 部分装飾で別フォントが指定されていて「上書き」OFFの場合は装飾側のフォントを復元
                if (!BaseSpec.OverrideDecorationsFont && decorations != null && decorations.Count > 0)
                {
                    RestoreOtherFontDecorations(factory6, textLayout, BaseSpec, cleanText, decorations);
                }
            }

            // 2. 簡易カーニング連携ルール（対象文字ごとの範囲適用）
            if (KerningRules.Count > 0)
            {
                foreach (KerningVariableRule rule in KerningRules)
                {
                    List<TextRange> matchedRanges = SimpleKerningMatcher.ComputeMatchedRanges(cleanText, fixedText, rule.FilterChain);
                    if (matchedRanges.Count == 0)
                        continue;

                    VariableFontFontSpec spec = rule.FontSpec;
                    IDWriteFontCollection? targetCollection = ResolveCollection(spec.CustomFontFilePath);

                    foreach (TextRange range in matchedRanges)
                    {
                        if (targetCollection != null)
                            textLayout.SetFontCollection(targetCollection, range);

                        textLayout.SetFontFamilyName(spec.TypographicFamilyName, range);
                        layout4.SetFontAxisValues(spec.EffectiveAxes, spec.EffectiveAxes.Length, range);
                    }
                }
            }

            layout4.AutomaticFontAxes = AnyHasOpszAxis ? AutomaticFontAxes.None : AutomaticFontAxes.OpticalSize;
        }
        finally
        {
            systemTypoCollection?.Dispose();
            foreach (IDWriteFontCollection2 c in customCollections.Values)
                c.Dispose();
        }

        return RecalculateLayoutPosition(textLayout, textFormat, lineHeight);
    }

    public void ApplyToRubyLayout(IDWriteFactory? factory, IDWriteTextLayout rubyLayout)
    {
        if (BaseSpec == null)
            return;

        using IDWriteFactory6 factory6 = factory != null
            ? factory.QueryInterface<IDWriteFactory6>()
            : DWrite.DWriteCreateFactory<IDWriteFactory6>();

        IDWriteFontCollection2? baseCollection = null;
        try
        {
            baseCollection = !string.IsNullOrWhiteSpace(BaseSpec.CustomFontFilePath)
                ? VariableFontService.CreateCustomFontCollection(factory6, BaseSpec.CustomFontFilePath)
                : factory6.GetSystemFontCollection((RawBool)false, FontFamilyModel.Typographic);
        }
        catch
        {
            baseCollection?.Dispose();
            baseCollection = null;
        }

        using IDWriteFontCollection2? baseCollectionScope = baseCollection;
        var range = new TextRange(0, 65535);
        if (baseCollectionScope != null)
            rubyLayout.SetFontCollection(baseCollectionScope, range);

        rubyLayout.SetFontFamilyName(BaseSpec.TypographicFamilyName, range);

        using IDWriteTextLayout4 layout4 = rubyLayout.QueryInterface<IDWriteTextLayout4>();
        layout4.AutomaticFontAxes = BaseSpec.HasOpszAxis ? AutomaticFontAxes.None : AutomaticFontAxes.OpticalSize;
        layout4.SetFontAxisValues(BaseSpec.EffectiveAxes, BaseSpec.EffectiveAxes.Length, range);
    }

    private void RestoreOtherFontDecorations(
        IDWriteFactory6 factory6,
        IDWriteTextLayout textLayout,
        VariableFontFontSpec baseSpec,
        string cleanText,
        IReadOnlyList<TextDecoration> decorations)
    {
        List<int> lineBreaks = CollectLineBreakPositions(cleanText);
        YukkuriMovieMaker.Settings.Font defaultFont = FindYmmFont(BaseItemFontName) ?? new YukkuriMovieMaker.Settings.Font();
        IDWriteFontCollection2? wssCollection = null;

        try
        {
            foreach (TextDecoration decoration in decorations)
            {
                if ((object)decoration == null || decoration.IsLineBreak)
                    continue;

                if (string.IsNullOrWhiteSpace(decoration.Font) ||
                    string.Equals(decoration.Font, BaseItemFontName, StringComparison.Ordinal))
                    continue;

                int beforeCount = lineBreaks.Count(p => p < decoration.Start);
                int insideCount = lineBreaks.Count(p => p >= decoration.Start && p < decoration.Start + decoration.Length);
                var range = new TextRange(decoration.Start + beforeCount, decoration.Length + insideCount);
                if (range.Length <= 0)
                    continue;

                YukkuriMovieMaker.Settings.Font decFont = FindYmmFont(decoration.Font) ?? defaultFont;

                if (wssCollection == null)
                {
                    try
                    {
                        wssCollection = factory6.GetSystemFontCollection((RawBool)false, FontFamilyModel.WeightStretchStyle);
                    }
                    catch
                    {
                    }
                }

                if (wssCollection != null)
                    textLayout.SetFontCollection(wssCollection, range);

                textLayout.SetFontWeight(
                    (!decoration.IsBold && !baseSpec.IsBold) || decFont.CanonicalFontWeight >= YmmFontWeight.Bold
                        ? (DWriteFontWeight)decFont.CanonicalFontWeight
                        : DWriteFontWeight.Bold,
                    range);
                textLayout.SetFontStyle(
                    decoration.IsItalic || baseSpec.IsItalic
                        ? DWriteFontStyle.Italic
                        : (DWriteFontStyle)decFont.CanonicalFontStyle,
                    range);
                textLayout.SetFontStretch((DWriteFontStretch)decFont.CanonicalFontStretch, range);
                textLayout.SetFontFamilyName(decFont.CanonicalFontName, range);
            }
        }
        finally
        {
            wssCollection?.Dispose();
        }
    }

    public static PointF? RecalculateLayoutPosition(
        IDWriteTextLayout textLayout,
        IDWriteTextFormat textFormat,
        double lineHeight)
    {
        using IDWriteTextLayout3 layout3 = textLayout.QueryInterface<IDWriteTextLayout3>();

        layout3.SetLineSpacing(LineSpacingMethod.Default, 0f, 0f);
        LineMetrics[] metrics1 = layout3.LineMetrics;
        if (metrics1.Length == 0)
            return null;

        LineMetrics lineMetric1 = metrics1[0];
        float baselineRatio = lineMetric1.Height == 0f ? 0f : lineMetric1.Baseline / lineMetric1.Height;
        layout3.SetLineSpacing(
            LineSpacingMethod.Proportional,
            (float)lineHeight / 100f,
            (float)lineHeight / 100f * baselineRatio);

        LineMetrics[] metrics2 = layout3.LineMetrics;
        if (metrics2.Length == 0)
            return null;

        LineMetrics lineMetric2 = metrics2[0];
        float yOffset = textFormat.ParagraphAlignment switch
        {
            ParagraphAlignment.Near => lineMetric1.Baseline - lineMetric2.Baseline,
            ParagraphAlignment.Center =>
                -(lineMetric1.Height - lineMetric1.Baseline) + lineMetric1.Height / 2f
                - (-(lineMetric2.Height - lineMetric2.Baseline) + lineMetric2.Height / 2f),
            _ => (lineMetric2.Height - lineMetric2.Baseline) - (lineMetric1.Height - lineMetric1.Baseline),
        };

        if (textFormat.ReadingDirection == ReadingDirection.LeftToRight)
        {
            float layoutWidth = layout3.Metrics.LayoutWidth;
            float x = textFormat.TextAlignment switch
            {
                TextAlignment.Leading => 0f,
                TextAlignment.Trailing => -layoutWidth,
                TextAlignment.Center => -layoutWidth / 2f,
                _ => 0f,
            };
            return new PointF(x, yOffset);
        }
        else
        {
            float layoutHeight = layout3.Metrics.LayoutHeight;
            float y = textFormat.TextAlignment switch
            {
                TextAlignment.Leading => 0f,
                TextAlignment.Trailing => -layoutHeight,
                TextAlignment.Center => -layoutHeight / 2f,
                _ => 0f,
            };
            return new PointF(-yOffset, y);
        }
    }

    private static YukkuriMovieMaker.Settings.Font? FindYmmFont(string? fontName)
    {
        if (string.IsNullOrEmpty(fontName))
            return null;

        try
        {
            YmmFontSettings? settings = SettingsBase<YmmFontSettings>.Default;
            if (settings == null)
                return null;

            return settings.SystemFonts
                .Concat(settings.CustomFonts)
                .FirstOrDefault(f => f.FontName == fontName);
        }
        catch
        {
            return null;
        }
    }

    private static List<int> CollectLineBreakPositions(string text)
    {
        var list = new List<int>();
        for (int i = 0; i < text.Length - 1; i++)
        {
            if (text[i] == '\r' && text[i + 1] == '\n')
                list.Add(i);
        }
        return list;
    }

    private static void ApplyAlignmentAndDirection(IDWriteTextFormat textFormat, BasePoint basePoint)
    {
        switch (basePoint)
        {
            case BasePoint.LeftTop:
            case BasePoint.CenterTop:
            case BasePoint.RightTop:
            case BasePoint.LeftCenter:
            case BasePoint.CenterCenter:
            case BasePoint.RightCenter:
            case BasePoint.LeftBottom:
            case BasePoint.CenterBottom:
            case BasePoint.RightBottom:
                textFormat.ReadingDirection = ReadingDirection.LeftToRight;
                textFormat.FlowDirection = FlowDirection.TopToBottom;
                break;
            default:
                textFormat.ReadingDirection = ReadingDirection.TopToBottom;
                textFormat.FlowDirection = FlowDirection.RightToLeft;
                break;
        }

        switch (basePoint)
        {
            case BasePoint.LeftTop:
            case BasePoint.LeftCenter:
            case BasePoint.LeftBottom:
            case BasePoint.VTopRight:
            case BasePoint.VTopCenter:
            case BasePoint.VTopLeft:
                textFormat.TextAlignment = TextAlignment.Leading;
                break;
            case BasePoint.CenterTop:
            case BasePoint.CenterCenter:
            case BasePoint.CenterBottom:
            case BasePoint.VCenterRight:
            case BasePoint.VCenterCenter:
            case BasePoint.VCenterLeft:
                textFormat.TextAlignment = TextAlignment.Center;
                break;
            case BasePoint.RightTop:
            case BasePoint.RightCenter:
            case BasePoint.RightBottom:
            case BasePoint.VBottomRight:
            case BasePoint.VBottomCenter:
            case BasePoint.VBottomLeft:
                textFormat.TextAlignment = TextAlignment.Trailing;
                break;
        }

        switch (basePoint)
        {
            case BasePoint.LeftTop:
            case BasePoint.CenterTop:
            case BasePoint.RightTop:
            case BasePoint.VTopRight:
            case BasePoint.VCenterRight:
            case BasePoint.VBottomRight:
                textFormat.ParagraphAlignment = ParagraphAlignment.Near;
                break;
            case BasePoint.LeftCenter:
            case BasePoint.CenterCenter:
            case BasePoint.RightCenter:
            case BasePoint.VTopCenter:
            case BasePoint.VCenterCenter:
            case BasePoint.VBottomCenter:
                textFormat.ParagraphAlignment = ParagraphAlignment.Center;
                break;
            case BasePoint.LeftBottom:
            case BasePoint.CenterBottom:
            case BasePoint.RightBottom:
            case BasePoint.VTopLeft:
            case BasePoint.VCenterLeft:
            case BasePoint.VBottomLeft:
                textFormat.ParagraphAlignment = ParagraphAlignment.Far;
                break;
        }
    }

    public bool Equals(VariableFontEvalState? other)
    {
        if (ReferenceEquals(this, other))
            return true;
        if (other is null)
            return false;

        if (!Equals(BaseSpec, other.BaseSpec) ||
            Math.Abs(FontSize - other.FontSize) > 1e-4 ||
            BasePoint != other.BasePoint ||
            !string.Equals(BaseItemFontName, other.BaseItemFontName, StringComparison.Ordinal) ||
            KerningRules.Count != other.KerningRules.Count)
        {
            return false;
        }

        for (int i = 0; i < KerningRules.Count; i++)
        {
            if (!KerningRules[i].Equals(other.KerningRules[i]))
                return false;
        }

        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as VariableFontEvalState);

    public override int GetHashCode()
    {
        return HashCode.Combine(BaseSpec, KerningRules.Count, FontSize, BasePoint, BaseItemFontName);
    }
}
