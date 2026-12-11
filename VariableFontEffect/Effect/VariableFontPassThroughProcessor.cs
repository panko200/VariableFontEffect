using Vortice.Direct2D1;
using VariableFontEffect.Patches;
using YukkuriMovieMaker.Player.Video;

namespace VariableFontEffect.Effect;

/// <summary>
/// 入力画像をそのまま素通りさせるパススルー映像エフェクトプロセッサ。
/// バリアブルフォントの適用は DirectWrite レイアウト構築時に Harmony パッチで行う。
/// </summary>
internal sealed class VariableFontPassThroughProcessor : IVideoEffectProcessor
{
    private readonly VariableFontEffect _ownerEffect;
    private ID2D1Image? input;

    internal VariableFontPassThroughProcessor(VariableFontEffect ownerEffect)
    {
        _ownerEffect = ownerEffect;
    }

    public ID2D1Image Output => input!;

    public void SetInput(ID2D1Image? input)
    {
        this.input = input;
    }

    public void ClearInput()
    {
        input = null;
    }

    public DrawDescription Update(EffectDescription effectDescription)
    {
        VariableFontPatches.OnPassThroughProcessorUpdate(_ownerEffect, effectDescription);
        return effectDescription.DrawDescription;
    }

    public void Dispose()
    {
        input = null;
    }
}
