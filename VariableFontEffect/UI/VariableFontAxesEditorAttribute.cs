using System;
using System.Windows;
using YukkuriMovieMaker.Commons;

namespace VariableFontEffect.UI;

[AttributeUsage(AttributeTargets.Property)]
public sealed class VariableFontAxesEditorAttribute : PropertyEditorAttribute2
{
    public VariableFontAxesEditorAttribute()
    {
        PropertyEditorSize = PropertyEditorSize.FullWidth;
    }

    public override FrameworkElement Create() => new VariableFontAxesEditor();

    public override void SetBindings(FrameworkElement control, ItemProperty[] itemProperties)
    {
        if (control is VariableFontAxesEditor editor)
            editor.SetItemProperties(itemProperties);
    }

    public override void ClearBindings(FrameworkElement control)
    {
        if (control is VariableFontAxesEditor editor)
            editor.ClearItemProperties();
    }
}
