using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using VariableFontEffect.DirectWrite;
using YukkuriMovieMaker.Commons;

namespace VariableFontEffect.Effect;

/// <summary>
/// バリアブルフォントの 1 本の軸と、そのキーフレーム対応アニメーション値を保持するモデル。
/// </summary>
public class VariableFontAxisEntry : Animatable
{
    private string tag = string.Empty;
    private string displayName = string.Empty;
    private double minValue;
    private double maxValue = 1000.0;
    private double defaultValue;

    public string Tag
    {
        get => tag;
        set => Set(ref tag, value);
    }

    public string DisplayName
    {
        get => displayName;
        set => Set(ref displayName, value);
    }

    public double MinValue
    {
        get => minValue;
        set => Set(ref minValue, value);
    }

    public double MaxValue
    {
        get => maxValue;
        set => Set(ref maxValue, value);
    }

    public double DefaultValue
    {
        get => defaultValue;
        set => Set(ref defaultValue, value);
    }

    /// <summary>
    /// 軸の現在値・キーフレームアニメーション。
    /// デシリアライズ時の値域クリップを防ぐため広めの範囲で保持し、評価時に軸の Min/Max でクランプする。
    /// </summary>
    public Animation Value { get; } = new Animation(0.0, -100000.0, 100000.0);

    [JsonConstructor]
    public VariableFontAxisEntry()
    {
    }

    public VariableFontAxisEntry(VariableAxisMetadata meta)
    {
        tag = meta.Tag;
        displayName = meta.DisplayName;
        minValue = meta.MinValue;
        maxValue = meta.MaxValue;
        defaultValue = meta.DefaultValue;

        if (Value.Values.Count > 0)
            Value.Values[0].Value = meta.DefaultValue;
    }

    public void UpdateMetadata(VariableAxisMetadata meta)
    {
        if (DisplayName != meta.DisplayName)
            DisplayName = meta.DisplayName;
        if (Math.Abs(MinValue - meta.MinValue) > 1e-6)
            MinValue = meta.MinValue;
        if (Math.Abs(MaxValue - meta.MaxValue) > 1e-6)
            MaxValue = meta.MaxValue;
        if (Math.Abs(DefaultValue - meta.DefaultValue) > 1e-6)
            DefaultValue = meta.DefaultValue;
    }

    public float EvaluateClamped(long frame, long length, int fps)
    {
        double raw = Value.GetValue(frame, length, fps);
        if (double.IsNaN(raw) || double.IsInfinity(raw))
            raw = DefaultValue;
        double min = Math.Min(MinValue, MaxValue);
        double max = Math.Max(MinValue, MaxValue);
        return (float)Math.Clamp(raw, min, max);
    }

    public void SetStaticValue(double newValue)
    {
        double min = Math.Min(MinValue, MaxValue);
        double max = Math.Max(MinValue, MaxValue);
        double clamped = Math.Clamp(newValue, min, max);

        if (Value.AnimationType != AnimationType.なし)
            Value.AnimationType = AnimationType.なし;

        if (Value.Values.Count > 0)
            Value.Values[0].Value = clamped;
    }

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        yield return Value;
    }
}
