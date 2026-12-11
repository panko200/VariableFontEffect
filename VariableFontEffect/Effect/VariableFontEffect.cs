using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using Newtonsoft.Json;
using VariableFontEffect.DirectWrite;
using VariableFontEffect.UI;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.ItemEditor.CustomVisibilityAttributes;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Settings;

namespace VariableFontEffect.Effect;

/// <summary>
/// テキスト・字幕・グループ制御アイテムにバリアブルフォントの軸パラメータを提供する映像エフェクト。
/// 実際の文字描画は Harmony パッチ経由で YMM4 の DirectWrite パイプラインに適用される。
/// </summary>
[VideoEffect(
    "バリアブルフォント",
    ["描画"],
    ["variable", "font", "vf", "バリアブル", "フォント"])]
public class VariableFontEffect : VideoEffectBase
{
    private bool useSimpleKerning;
    private VariableFontSourceMode fontSourceMode = VariableFontSourceMode.ItemFont;
    private string systemFontFamily = string.Empty;
    private string fontFilePath = string.Empty;
    private ImmutableList<VariableFontAxisEntry> axes = ImmutableList<VariableFontAxisEntry>.Empty;
    private bool applyToRuby = true;
    private bool overrideDecorationsFont;

    public VariableFontEffect()
    {
        VariableFontPlugin.EnsureInitialized();
        UndoRedoCommandCreated += (_, _) => OnPropertyChanged(nameof(Label));
    }

    [JsonIgnore]
    public override string Label
    {
        get
        {
            string prefix = UseSimpleKerning ? "バリアブルフォント [カーニング連携]" : "バリアブルフォント";
            if (Axes.IsEmpty)
                return prefix;

            string summary = string.Join(", ", Axes.Take(3).Select(a => $"{a.Tag}:{a.EvaluateClamped(0, 1, 30):0.##}"));
            return Axes.Count > 3
                ? $"{prefix} ({summary}, ...)"
                : $"{prefix} ({summary})";
        }
    }

    [Display(GroupName = "バリアブルフォント", Name = "簡易カーニング連携", Description = "ONにすると簡易カーニング内のエフェクトに配置した際、対象文字ごとにパラメータを適用します（OFFでテキスト全体に単体適用）", Order = 5)]
    [ToggleSlider]
    public bool UseSimpleKerning
    {
        get => useSimpleKerning;
        set => Set(ref useSimpleKerning, value, nameof(UseSimpleKerning), nameof(Label));
    }

    [Display(GroupName = "バリアブルフォント", Name = "フォント指定", Description = "バリアブルフォントの取得元を選択します", Order = 10)]
    [EnumComboBox]
    public VariableFontSourceMode FontSourceMode
    {
        get => fontSourceMode;
        set => Set(ref fontSourceMode, value, nameof(FontSourceMode), nameof(Label));
    }

    [Display(GroupName = "バリアブルフォント", Name = "バリアブルフォント", Description = "Windows にインストールされているバリアブルフォントを選択します", Order = 20)]
    [ShowPropertyEditorWhen(nameof(FontSourceMode), VariableFontSourceMode.SystemFont)]
    [VariableFontFamilySelector]
    public string SystemFontFamily
    {
        get => systemFontFamily;
        set => Set(ref systemFontFamily, value, nameof(SystemFontFamily), nameof(Label));
    }

    [Display(GroupName = "バリアブルフォント", Name = "フォントファイル", Description = "外部のバリアブルフォントファイル (.ttf / .otf / .ttc / .otc) を指定します", Order = 30)]
    [ShowPropertyEditorWhen(nameof(FontSourceMode), VariableFontSourceMode.FontFile)]
    [FileSelector(FileGroupType.None, FileType = FileType.None, CustomFilterName = "フォントファイル", CustomFilterValue = "*.ttf;*.otf;*.ttc;*.otc")]
    public string FontFilePath
    {
        get => fontFilePath;
        set => Set(ref fontFilePath, value, nameof(FontFilePath), nameof(Label));
    }

    [Display(GroupName = "バリアブルフォント", Name = "パラメータ", Order = 40)]
    [VariableFontAxesEditor]
    public ImmutableList<VariableFontAxisEntry> Axes
    {
        get => axes;
        set => Set(ref axes, value ?? ImmutableList<VariableFontAxisEntry>.Empty, nameof(Axes), nameof(Label));
    }

    [Display(GroupName = "バリアブルフォント", Name = "ルビにも適用", Description = "テキスト内のルビ（ふりがな）にも同じフォントと軸パラメータを適用します", Order = 50)]
    [ToggleSlider]
    public bool ApplyToRuby
    {
        get => applyToRuby;
        set => Set(ref applyToRuby, value);
    }

    [Display(GroupName = "バリアブルフォント", Name = "部分装飾フォントを上書き", Description = "ONにすると、リッチテキスト装飾で別フォントが指定された部分にもこのバリアブルフォント・軸を適用します", Order = 60)]
    [ToggleSlider]
    public bool OverrideDecorationsFont
    {
        get => overrideDecorationsFont;
        set => Set(ref overrideDecorationsFont, value);
    }

    /// <summary>
    /// 現在のモードとアイテムのフォント名から、適用対象のバリアブルフォント情報を解決します。
    /// </summary>
    public VariableFontInfo? ResolveFontInfo(string? itemFontName)
    {
        return FontSourceMode switch
        {
            VariableFontSourceMode.ItemFont => VariableFontService.FindSystemVariableFont(itemFontName),
            VariableFontSourceMode.SystemFont => VariableFontService.FindSystemVariableFont(SystemFontFamily),
            VariableFontSourceMode.FontFile => VariableFontService.GetFontFileVariableFont(FontFilePath),
            _ => null,
        };
    }

    /// <summary>
    /// 解決されたバリアブルフォントの軸定義に合わせて <see cref="Axes"/> を同期します。
    /// 同一タグが既に存在する場合は既存のアニメーション設定を維持します。
    /// </summary>
    public bool SyncAxesWithFont(VariableFontInfo? fontInfo)
    {
        if (fontInfo == null || !fontInfo.HasVariableAxes)
            return false;

        var existingByTag = new Dictionary<string, VariableFontAxisEntry>(StringComparer.Ordinal);
        foreach (VariableFontAxisEntry entry in Axes)
        {
            if (!string.IsNullOrEmpty(entry.Tag) && !existingByTag.ContainsKey(entry.Tag))
                existingByTag[entry.Tag] = entry;
        }

        var builder = ImmutableList.CreateBuilder<VariableFontAxisEntry>();
        bool structureChanged = Axes.Count != fontInfo.Axes.Count;

        for (int i = 0; i < fontInfo.Axes.Count; i++)
        {
            VariableAxisMetadata meta = fontInfo.Axes[i];
            if (existingByTag.TryGetValue(meta.Tag, out VariableFontAxisEntry? existing))
            {
                existing.UpdateMetadata(meta);
                builder.Add(existing);
                if (!structureChanged && (i >= Axes.Count || !ReferenceEquals(Axes[i], existing)))
                    structureChanged = true;
            }
            else
            {
                builder.Add(new VariableFontAxisEntry(meta));
                structureChanged = true;
            }
        }

        if (!structureChanged)
            return false;

        Axes = builder.ToImmutable();
        return true;
    }

    /// <summary>
    /// 名前付きインスタンス（プリセット）の軸値を適用します。
    /// </summary>
    public void ApplyNamedInstance(VariableFontNamedInstance instance)
    {
        var map = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach ((string tag, float val) in instance.AxisValues)
            map[tag] = val;

        foreach (VariableFontAxisEntry entry in Axes)
        {
            if (map.TryGetValue(entry.Tag, out float val))
                entry.SetStaticValue(val);
        }

        OnPropertyChanged(nameof(Label));
    }

    /// <summary>
    /// すべての軸をフォントのデフォルト値にリセットします。
    /// </summary>
    public void ResetAxesToDefault()
    {
        foreach (VariableFontAxisEntry entry in Axes)
            entry.SetStaticValue(entry.DefaultValue);

        OnPropertyChanged(nameof(Label));
    }

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        return axes ?? ImmutableList<VariableFontAxisEntry>.Empty;
    }

    public override IEnumerable<string> CreateExoVideoFilters(int keyFrameIndex, ExoOutputDescription exoOutputDescription)
    {
        return Array.Empty<string>();
    }

    public override IVideoEffectProcessor CreateVideoEffect(IGraphicsDevicesAndContext devices)
    {
        VariableFontPlugin.EnsureInitialized();
        return new VariableFontPassThroughProcessor(this);
    }

    public override IEnumerable<string> GetFiles()
    {
        if (FontSourceMode == VariableFontSourceMode.FontFile && !string.IsNullOrWhiteSpace(FontFilePath))
            yield return FontFilePath;
    }

    public override void ReplaceFile(string from, string to)
    {
        if (FontSourceMode == VariableFontSourceMode.FontFile &&
            string.Equals(FontFilePath, from, StringComparison.OrdinalIgnoreCase))
        {
            FontFilePath = to;
        }
    }
}
