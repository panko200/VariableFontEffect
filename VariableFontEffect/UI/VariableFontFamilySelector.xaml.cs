using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using VariableFontEffect.DirectWrite;
using VariableFontEffect.Effect;
using VfEffect = VariableFontEffect.Effect.VariableFontEffect;
using YukkuriMovieMaker.Commons;

namespace VariableFontEffect.UI;

public partial class VariableFontFamilySelector : UserControl, IPropertyEditorControl
{
    private ItemProperty[]? _itemProperties;
    private INotifyPropertyChanged? _primaryNotifier;
    private bool _isUpdatingUi;

    public event EventHandler? BeginEdit;
    public event EventHandler? EndEdit;

    public VariableFontFamilySelector()
    {
        InitializeComponent();
        LoadFonts(forceRefresh: false);
    }

    internal void SetItemProperties(ItemProperty[] itemProperties)
    {
        ClearItemProperties();
        _itemProperties = itemProperties;

        if (_itemProperties.Length > 0 && _itemProperties[0].PropertyOwner is INotifyPropertyChanged npc)
        {
            _primaryNotifier = npc;
            _primaryNotifier.PropertyChanged += Owner_PropertyChanged;
        }

        SyncSelectionFromModel();
    }

    internal void ClearItemProperties()
    {
        if (_primaryNotifier != null)
        {
            _primaryNotifier.PropertyChanged -= Owner_PropertyChanged;
            _primaryNotifier = null;
        }
        _itemProperties = null;
    }

    private void Owner_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(VfEffect.SystemFontFamily))
        {
            Dispatcher.InvokeAsync(SyncSelectionFromModel);
        }
    }

    private void LoadFonts(bool forceRefresh)
    {
        IReadOnlyList<VariableFontInfo> fonts = VariableFontService.GetSystemVariableFonts(forceRefresh);
        _isUpdatingUi = true;
        try
        {
            FontComboBox.ItemsSource = fonts;
        }
        finally
        {
            _isUpdatingUi = false;
        }
    }

    private void SyncSelectionFromModel()
    {
        if (_itemProperties == null || _itemProperties.Length == 0)
            return;

        string? current = _itemProperties[0].GetValue<string>();
        _isUpdatingUi = true;
        try
        {
            if (string.IsNullOrWhiteSpace(current))
            {
                FontComboBox.SelectedIndex = -1;
            }
            else
            {
                var list = FontComboBox.ItemsSource as IReadOnlyList<VariableFontInfo>;
                VariableFontInfo? matched = list?.FirstOrDefault(f => f.MatchesAlias(current));
                FontComboBox.SelectedValue = matched?.TypographicFamilyName ?? current;
            }
        }
        finally
        {
            _isUpdatingUi = false;
        }
    }

    private void FontComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi || _itemProperties == null || _itemProperties.Length == 0)
            return;

        if (FontComboBox.SelectedValue is not string selectedFamily)
            return;

        BeginEdit?.Invoke(this, EventArgs.Empty);
        try
        {
            foreach (ItemProperty prop in _itemProperties)
                prop.SetValue(selectedFamily);
        }
        finally
        {
            EndEdit?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        LoadFonts(forceRefresh: true);
        SyncSelectionFromModel();
    }
}
