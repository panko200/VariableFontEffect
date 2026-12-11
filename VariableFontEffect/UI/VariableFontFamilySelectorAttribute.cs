using System;
using System.Windows;
using YukkuriMovieMaker.Commons;

namespace VariableFontEffect.UI;

[AttributeUsage(AttributeTargets.Property)]
public sealed class VariableFontFamilySelectorAttribute : PropertyEditorAttribute2
{
    public override FrameworkElement Create() => new VariableFontFamilySelector();

    public override void SetBindings(FrameworkElement control, ItemProperty[] itemProperties)
    {
        if (control is VariableFontFamilySelector selector)
            selector.SetItemProperties(itemProperties);
    }

    public override void ClearBindings(FrameworkElement control)
    {
        if (control is VariableFontFamilySelector selector)
            selector.ClearItemProperties();
    }
}
