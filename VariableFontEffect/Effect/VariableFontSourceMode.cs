using System.ComponentModel.DataAnnotations;

namespace VariableFontEffect.Effect;

/// <summary>
/// バリアブルフォントの参照元モード。
/// YMM4 の ShowPropertyEditorWhenAttribute が Enum.HasFlag を使用するため、
/// 0 を割り当てずビットフラグとして一意な値（1, 2, 4）を使用する。
/// </summary>
public enum VariableFontSourceMode
{
    [Display(Name = "アイテムのフォントを使用", Description = "テキスト・字幕アイテムに設定されているフォントをバリアブルフォントとして扱います")]
    ItemFont = 1,

    [Display(Name = "インストール済みバリアブルフォント", Description = "Windows にインストール済みのバリアブルフォントを指定します")]
    SystemFont = 2,

    [Display(Name = "フォントファイル (.ttf/.otf)", Description = "任意のバリアブルフォントファイルを直接読み込んで使用します")]
    FontFile = 4,
}
