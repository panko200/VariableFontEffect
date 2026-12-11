using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using VariableFontEffect.DirectWrite;
using VariableFontEffect.Effect;
using VariableFontEffect.Patches;
using VfEffect = VariableFontEffect.Effect.VariableFontEffect;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace VariableFontEffect.UI;

public partial class VariableFontAxesEditor : UserControl, IPropertyEditorControl2
{
    private readonly List<AnimationSlider> _activeSliders = [];
    private readonly List<(INotifyPropertyChanged Source, PropertyChangedEventHandler Handler)> _subscriptions = [];

    private ItemProperty[]? _itemProperties;
    private IEditorInfo? _editorInfo;
    private VariableFontInfo? _resolvedFontInfo;
    private bool _isUpdatingUi;
    private bool _isRebuildQueued;
    private bool _kerningButtonTargetValue;

    public event EventHandler? BeginEdit;
    public event EventHandler? EndEdit;

    public VariableFontAxesEditor()
    {
        InitializeComponent();
        Loaded += (_, _) => OnLoadedRefresh();
        Unloaded += (_, _) => ClearSubscriptions();
    }

    public void SetEditorInfo(IEditorInfo? info)
    {
        _editorInfo = info;
        foreach (AnimationSlider slider in _activeSliders)
        {
            slider.SetEditorInfo(info);
        }
    }

    internal void SetItemProperties(ItemProperty[] itemProperties)
    {
        ClearItemProperties();
        _itemProperties = itemProperties;
        SubscribePropertyChanges();
        RebuildUi();
    }

    internal void ClearItemProperties()
    {
        ClearSubscriptions();
        ClearSliders();
        _itemProperties = null;
        _resolvedFontInfo = null;
        KerningBanner.Visibility = Visibility.Collapsed;
        HeaderPanel.Visibility = Visibility.Collapsed;
        StatusBanner.Visibility = Visibility.Collapsed;
    }

    private void OnLoadedRefresh()
    {
        if (_itemProperties == null)
            return;

        ClearSubscriptions();
        SubscribePropertyChanges();
        RebuildUi();
    }

    private void SubscribePropertyChanges()
    {
        if (_itemProperties == null)
            return;

        var seen = new HashSet<object>();
        foreach (ItemProperty prop in _itemProperties)
        {
            if (prop.PropertyOwner is INotifyPropertyChanged ownerNpc && seen.Add(ownerNpc))
            {
                PropertyChangedEventHandler handler = Effect_PropertyChanged;
                ownerNpc.PropertyChanged += handler;
                _subscriptions.Add((ownerNpc, handler));
            }

            if (prop.PropertyOwner is VfEffect vfe)
            {
                (object? hostItem, _) = ResolveHostContext(vfe, prop.Item);
                if (hostItem is INotifyPropertyChanged itemNpc && seen.Add(itemNpc))
                {
                    PropertyChangedEventHandler handler = OwnerItem_PropertyChanged;
                    itemNpc.PropertyChanged += handler;
                    _subscriptions.Add((itemNpc, handler));
                }

                if (hostItem is VoiceItem vi && vi.Character is INotifyPropertyChanged charNpc && seen.Add(charNpc))
                {
                    PropertyChangedEventHandler handler = Character_PropertyChanged;
                    charNpc.PropertyChanged += handler;
                    _subscriptions.Add((charNpc, handler));
                }
            }
        }
    }

    private void ClearSubscriptions()
    {
        foreach ((INotifyPropertyChanged source, PropertyChangedEventHandler handler) in _subscriptions)
        {
            source.PropertyChanged -= handler;
        }
        _subscriptions.Clear();
    }

    private void Effect_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(VfEffect.UseSimpleKerning)
            or nameof(VfEffect.FontSourceMode)
            or nameof(VfEffect.SystemFontFamily)
            or nameof(VfEffect.FontFilePath)
            or nameof(VfEffect.Axes)
            or "")
        {
            QueueRebuildUi();
        }
    }

    private void OwnerItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TextItem.Font)
            or nameof(VoiceItem.Font)
            or nameof(VoiceItem.JimakuVisibility)
            or nameof(VoiceItem.Character)
            or nameof(Character.Font)
            or "")
        {
            if (sender is VoiceItem && e.PropertyName == nameof(VoiceItem.Character))
            {
                ClearSubscriptions();
                SubscribePropertyChanges();
            }
            QueueRebuildUi();
        }
    }

    private void Character_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Character.Font) or "")
        {
            QueueRebuildUi();
        }
    }

    private void QueueRebuildUi()
    {
        if (_isRebuildQueued)
            return;

        _isRebuildQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            _isRebuildQueued = false;
            if (_itemProperties != null)
                RebuildUi();
        });
    }

    private void RebuildUi()
    {
        ClearSliders();
        KerningBanner.Visibility = Visibility.Collapsed;
        HeaderPanel.Visibility = Visibility.Collapsed;
        StatusBanner.Visibility = Visibility.Collapsed;
        SwitchToSystemFontButton.Visibility = Visibility.Collapsed;
        _resolvedFontInfo = null;

        if (_itemProperties == null || _itemProperties.Length == 0)
            return;

        var effects = _itemProperties
            .Select(p =>
            {
                var effect = p.PropertyOwner as VfEffect;
                (object? hostItem, bool isInsideKerning) = effect != null
                    ? ResolveHostContext(effect, p.Item)
                    : (null, false);
                return new
                {
                    Effect = effect,
                    ItemFontName = GetOwnerItemFontName(hostItem),
                    IsInsideSimpleKerning = isInsideKerning
                };
            })
            .Where(x => x.Effect != null)
            .ToList();

        if (effects.Count == 0)
            return;

        VfEffect primaryEffect = effects[0].Effect!;
        string? primaryItemFont = effects[0].ItemFontName;
        bool isInsideSimpleKerning = effects[0].IsInsideSimpleKerning;

        UpdateKerningBanner(primaryEffect, isInsideSimpleKerning);

        VariableFontInfo? fontInfo = primaryEffect.ResolveFontInfo(primaryItemFont);

        // 複数選択時は全アイテムが同一のフォント軸構造かチェック
        if (effects.Count > 1 && fontInfo != null && fontInfo.HasVariableAxes)
        {
            foreach (var entry in effects.Skip(1))
            {
                VariableFontInfo? otherInfo = entry.Effect!.ResolveFontInfo(entry.ItemFontName);
                if (otherInfo == null ||
                    !string.Equals(otherInfo.TypographicFamilyName, fontInfo.TypographicFamilyName, StringComparison.OrdinalIgnoreCase) ||
                    otherInfo.Axes.Count != fontInfo.Axes.Count)
                {
                    ShowStatusBanner(
                        "異なるフォントのアイテムが複数選択されています。",
                        "パラメータを編集するには同じバリアブルフォントのアイテムのみを選択してください。",
                        showQuickSwitch: false);
                    return;
                }
            }
        }

        if (fontInfo == null || !fontInfo.HasVariableAxes)
        {
            ShowUnresolvedBanner(primaryEffect, primaryItemFont, fontInfo);
            return;
        }

        // 各エフェクトの軸リストをフォント定義と同期
        foreach (var entry in effects)
        {
            entry.Effect!.SyncAxesWithFont(fontInfo);
        }

        _resolvedFontInfo = fontInfo;

        // ヘッダー情報・プリセット構築
        HeaderPanel.Visibility = Visibility.Visible;
        FontTitleText.Text = fontInfo.DisplayName;
        string axisSummary = $"{fontInfo.Axes.Count} 本の可変軸  {fontInfo.AxesSummary}";
        FontSubtitleText.Text = isInsideSimpleKerning && primaryEffect.UseSimpleKerning
            ? $"簡易カーニング連携中  •  {axisSummary}"
            : axisSummary;

        _isUpdatingUi = true;
        try
        {
            if (fontInfo.NamedInstances.Count > 0)
            {
                PresetComboBox.Visibility = Visibility.Visible;
                PresetComboBox.ItemsSource = fontInfo.NamedInstances;
                PresetComboBox.SelectedIndex = -1;
            }
            else
            {
                PresetComboBox.Visibility = Visibility.Collapsed;
                PresetComboBox.ItemsSource = null;
            }
        }
        finally
        {
            _isUpdatingUi = false;
        }

        // 軸ごとの AnimationSlider を生成
        for (int i = 0; i < primaryEffect.Axes.Count; i++)
        {
            VariableFontAxisEntry primaryAxis = primaryEffect.Axes[i];
            Animation[] animations = effects
                .Where(e => i < e.Effect!.Axes.Count && e.Effect.Axes[i].Tag == primaryAxis.Tag)
                .Select(e => e.Effect!.Axes[i].Value)
                .ToArray();

            if (animations.Length == 0)
                animations = [primaryAxis.Value];

            AddAxisRow(primaryAxis, animations);
        }
    }

    private void UpdateKerningBanner(VfEffect effect, bool isInsideSimpleKerning)
    {
        if (isInsideSimpleKerning && !effect.UseSimpleKerning)
        {
            KerningBanner.Visibility = Visibility.Visible;
            KerningStatusText.Text = "簡易カーニング内に配置されています。「簡易カーニング連携」をONにすると対象文字ごとに適用されます。";
            KerningActionButton.Content = "簡易カーニング連携をONにする";
            _kerningButtonTargetValue = true;
        }
        else if (!isInsideSimpleKerning && effect.UseSimpleKerning)
        {
            KerningBanner.Visibility = Visibility.Visible;
            KerningStatusText.Text = "「簡易カーニング連携」がONですが、簡易カーニングの外に配置されています。1文字ずつ適用するには「簡易カーニング」内のエフェクトに追加してください。";
            KerningActionButton.Content = "単体モード (OFF) にする";
            _kerningButtonTargetValue = false;
        }
        else
        {
            KerningBanner.Visibility = Visibility.Collapsed;
        }
    }

    private (object? OwnerItem, bool IsInsideSimpleKerning) ResolveHostContext(
        VfEffect effect,
        object? directItem)
    {
        object? ownerItem = IsFontBearingItem(directItem) ? directItem : null;
        bool isInsideKerning = false;

        // 1. ビジュアル/ロジカルツリーを遡って外側の VideoEffectSelector から所有アイテムと簡易カーニング入れ子を検出
        DependencyObject? cur = this;
        while (cur != null)
        {
            if (cur is VideoEffectSelector selector && selector.ItemProperties != null)
            {
                foreach (ItemProperty p in selector.ItemProperties)
                {
                    if (SimpleKerningMatcher.IsSimpleKerningEffect(p.PropertyOwner) ||
                        SimpleKerningMatcher.IsSimpleKerningEffect(p.Item))
                    {
                        isInsideKerning = true;
                    }

                    if (ownerItem == null)
                    {
                        if (IsFontBearingItem(p.Item))
                            ownerItem = p.Item;
                        else if (IsFontBearingItem(p.PropertyOwner))
                            ownerItem = p.PropertyOwner;
                    }
                }
            }

            DependencyObject? next = (cur is Visual || cur is Visual3D)
                ? VisualTreeHelper.GetParent(cur)
                : null;
            cur = next ?? LogicalTreeHelper.GetParent(cur);
        }

        // 2. 描画時に登録された所有アイテム・カーニング状態で補完
        if (VariableFontOwnerRegistry.TryGet(effect, out object? regOwner, out bool regKerning))
        {
            ownerItem ??= regOwner;
            if (regKerning)
                isInsideKerning = true;
        }

        return (ownerItem, isInsideKerning);
    }

    private static bool IsFontBearingItem(object? obj)
    {
        return obj is TextItem or VoiceItem or Character;
    }

    private void AddAxisRow(VariableFontAxisEntry axis, Animation[] animations)
    {
        double min = Math.Min(axis.MinValue, axis.MaxValue);
        double max = Math.Max(axis.MinValue, axis.MaxValue);
        (string stringFormat, double delta) = FontAxisTagHelper.GetSliderFormatting(min, max);

        var rowGrid = new Grid
        {
            Margin = new Thickness(0, 2, 0, 2)
        };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130, GridUnitType.Pixel) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var labelStack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };

        var titleText = new TextBlock
        {
            Text = axis.DisplayName,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = $"{axis.DisplayName}\n範囲: {min:0.##} 〜 {max:0.##} (初期値: {axis.DefaultValue:0.##})"
        };

        var rangeText = new TextBlock
        {
            Text = $"{min:0.##} 〜 {max:0.##}",
            FontSize = 10,
            Opacity = 0.65
        };

        labelStack.Children.Add(titleText);
        labelStack.Children.Add(rangeText);
        Grid.SetColumn(labelStack, 0);
        rowGrid.Children.Add(labelStack);

        var slider = new AnimationSlider
        {
            StringFormat = stringFormat,
            Unit = string.Empty,
            Delta = delta,
            DefaultMin = min,
            DefaultMax = max,
            DefaultValue = Math.Clamp(axis.DefaultValue, min, max),
            Animation = axis.Value,
            Animations = animations,
            VerticalAlignment = VerticalAlignment.Center
        };
        slider.SetEditorInfo(_editorInfo);
        slider.BeginEdit += Slider_BeginEdit;
        slider.EndEdit += Slider_EndEdit;

        Grid.SetColumn(slider, 1);
        rowGrid.Children.Add(slider);

        _activeSliders.Add(slider);
        AxesListPanel.Children.Add(rowGrid);
    }

    private void ClearSliders()
    {
        foreach (AnimationSlider slider in _activeSliders)
        {
            slider.BeginEdit -= Slider_BeginEdit;
            slider.EndEdit -= Slider_EndEdit;
            slider.SetEditorInfo(null);
            slider.Animations = null;
            slider.Animation = null;
        }
        _activeSliders.Clear();
        AxesListPanel.Children.Clear();
    }

    private void ShowUnresolvedBanner(
        VfEffect effect,
        string? itemFontName,
        VariableFontInfo? resolvedStaticInfo)
    {
        switch (effect.FontSourceMode)
        {
            case VariableFontSourceMode.ItemFont:
                if (string.IsNullOrWhiteSpace(itemFontName))
                {
                    ShowStatusBanner(
                        "このアイテムからはフォント情報を取得できません。",
                        "グループ制御などで使う場合は「フォント指定」を「インストール済みバリアブルフォント」または「フォントファイル」に変更してください。",
                        showQuickSwitch: true);
                }
                else
                {
                    ShowStatusBanner(
                        $"現在のフォント「{itemFontName}」はバリアブルフォントではありません。",
                        "アイテム側のフォントを Noto Sans JP / Bahnschrift 等に変更するか、下のボタンからバリアブルフォントを選択できます。",
                        showQuickSwitch: true);
                }
                break;

            case VariableFontSourceMode.SystemFont:
                ShowStatusBanner(
                    string.IsNullOrWhiteSpace(effect.SystemFontFamily)
                        ? "バリアブルフォントが選択されていません。"
                        : $"「{effect.SystemFontFamily}」がシステムに見つからないか、バリアブル軸がありません。",
                    "上の「バリアブルフォント」ドロップダウンからフォントを選択してください。",
                    showQuickSwitch: false);
                break;

            case VariableFontSourceMode.FontFile:
                if (string.IsNullOrWhiteSpace(effect.FontFilePath))
                {
                    ShowStatusBanner(
                        "フォントファイルが指定されていません。",
                        "上の「フォントファイル」欄から .ttf / .otf 等のバリアブルフォントを選択してください。",
                        showQuickSwitch: false);
                }
                else if (resolvedStaticInfo != null)
                {
                    ShowStatusBanner(
                        $"「{resolvedStaticInfo.DisplayName}」は静的フォント（可変軸なし）です。",
                        "別のバリアブルフォントファイルを選択してください。",
                        showQuickSwitch: false);
                }
                else
                {
                    ShowStatusBanner(
                        "指定されたフォントファイルを読み込めませんでした。",
                        "ファイルが存在すること、および有効な .ttf / .otf / .ttc / .otc ファイルであることを確認してください。",
                        showQuickSwitch: false);
                }
                break;
        }
    }

    private void ShowStatusBanner(string title, string hint, bool showQuickSwitch)
    {
        StatusBanner.Visibility = Visibility.Visible;
        StatusText.Text = title;
        StatusHintText.Text = hint;
        SwitchToSystemFontButton.Visibility = showQuickSwitch && VariableFontService.GetSystemVariableFonts().Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private static string? GetOwnerItemFontName(object? item)
    {
        return item switch
        {
            TextItem textItem => textItem.Font,
            VoiceItem voiceItem => voiceItem.JimakuVisibility == JimakuVisibility.Custom
                ? voiceItem.Font
                : voiceItem.Character?.Font,
            Character character => character.Font,
            _ => null,
        };
    }

    private void Slider_BeginEdit(object? sender, EventArgs e)
    {
        BeginEdit?.Invoke(this, EventArgs.Empty);
    }

    private void Slider_EndEdit(object? sender, EventArgs e)
    {
        EndEdit?.Invoke(this, EventArgs.Empty);
    }

    private void KerningActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_itemProperties == null)
            return;

        BeginEdit?.Invoke(this, EventArgs.Empty);
        try
        {
            foreach (ItemProperty prop in _itemProperties)
            {
                if (prop.PropertyOwner is VfEffect effect)
                    effect.UseSimpleKerning = _kerningButtonTargetValue;
            }
        }
        finally
        {
            EndEdit?.Invoke(this, EventArgs.Empty);
        }
    }

    private void PresetComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi || _itemProperties == null)
            return;

        if (PresetComboBox.SelectedItem is not VariableFontNamedInstance instance)
            return;

        BeginEdit?.Invoke(this, EventArgs.Empty);
        try
        {
            foreach (ItemProperty prop in _itemProperties)
            {
                if (prop.PropertyOwner is VfEffect effect)
                    effect.ApplyNamedInstance(instance);
            }
        }
        finally
        {
            EndEdit?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ResetButton_Click(object sender, RoutedEventArgs e)
    {
        if (_itemProperties == null)
            return;

        BeginEdit?.Invoke(this, EventArgs.Empty);
        try
        {
            foreach (ItemProperty prop in _itemProperties)
            {
                if (prop.PropertyOwner is VfEffect effect)
                    effect.ResetAxesToDefault();
            }

            _isUpdatingUi = true;
            try
            {
                PresetComboBox.SelectedIndex = -1;
            }
            finally
            {
                _isUpdatingUi = false;
            }
        }
        finally
        {
            EndEdit?.Invoke(this, EventArgs.Empty);
        }
    }

    private void SwitchToSystemFontButton_Click(object sender, RoutedEventArgs e)
    {
        if (_itemProperties == null)
            return;

        IReadOnlyList<VariableFontInfo> systemFonts = VariableFontService.GetSystemVariableFonts();
        if (systemFonts.Count == 0)
            return;

        VariableFontInfo preferred =
            systemFonts.FirstOrDefault(f => f.MatchesAlias("Noto Sans JP"))
            ?? systemFonts.FirstOrDefault(f => f.MatchesAlias("Noto Serif JP"))
            ?? systemFonts.FirstOrDefault(f => f.MatchesAlias("Bahnschrift"))
            ?? systemFonts[0];

        BeginEdit?.Invoke(this, EventArgs.Empty);
        try
        {
            foreach (ItemProperty prop in _itemProperties)
            {
                if (prop.PropertyOwner is VfEffect effect)
                {
                    effect.FontSourceMode = VariableFontSourceMode.SystemFont;
                    effect.SystemFontFamily = preferred.TypographicFamilyName;
                    effect.SyncAxesWithFont(preferred);
                }
            }
        }
        finally
        {
            EndEdit?.Invoke(this, EventArgs.Empty);
        }
    }
}
