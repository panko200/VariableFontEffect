using System;
using System.Collections.Generic;
using System.Linq;
using Vortice.DirectWrite;

namespace VariableFontEffect.DirectWrite;

/// <summary>
/// バリアブルフォントの 1 本の可変軸に関するメタデータ。
/// </summary>
public sealed record VariableAxisMetadata(
    string Tag,
    FontAxisTag RawTag,
    string DisplayName,
    float MinValue,
    float MaxValue,
    float DefaultValue,
    bool IsHidden);

/// <summary>
/// バリアブルフォントに定義されている名前付きインスタンス（プリセット）。
/// </summary>
public sealed record VariableFontNamedInstance(
    string Name,
    IReadOnlyList<(string Tag, float Value)> AxisValues);

/// <summary>
/// DirectWrite から取得したバリアブルフォントのファミリー情報・軸・プリセット一式。
/// </summary>
public sealed class VariableFontInfo
{
    public string TypographicFamilyName { get; }
    public string DisplayName { get; }
    public IReadOnlyCollection<string> Aliases { get; }
    public IReadOnlyList<VariableAxisMetadata> Axes { get; }
    public IReadOnlyList<VariableFontNamedInstance> NamedInstances { get; }
    public string? CustomFontFilePath { get; }

    public bool HasVariableAxes => Axes.Count > 0;

    public string AxesSummary => Axes.Count == 0
        ? string.Empty
        : "[" + string.Join(", ", Axes.Select(a => a.Tag)) + "]";

    public string ComboDisplayName => Axes.Count == 0
        ? DisplayName
        : $"{DisplayName}  {AxesSummary}";

    public VariableFontInfo(
        string typographicFamilyName,
        string displayName,
        IReadOnlyCollection<string> aliases,
        IReadOnlyList<VariableAxisMetadata> axes,
        IReadOnlyList<VariableFontNamedInstance> namedInstances,
        string? customFontFilePath = null)
    {
        TypographicFamilyName = typographicFamilyName;
        DisplayName = displayName;
        Aliases = aliases;
        Axes = axes;
        NamedInstances = namedInstances;
        CustomFontFilePath = customFontFilePath;
    }

    public bool MatchesAlias(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        string trimmed = name.Trim();
        if (string.Equals(TypographicFamilyName, trimmed, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(DisplayName, trimmed, StringComparison.OrdinalIgnoreCase))
            return true;

        foreach (string alias in Aliases)
        {
            if (string.Equals(alias, trimmed, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
