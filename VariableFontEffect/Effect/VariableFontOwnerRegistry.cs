using System;
using System.Runtime.CompilerServices;

namespace VariableFontEffect.Effect;

/// <summary>
/// 描画パイプライン評価時に記録されたエフェクトの所有アイテム（TextItem / VoiceItem 等）と
/// 簡易カーニング入れ子状態のフォールバック参照テーブル。
/// </summary>
internal static class VariableFontOwnerRegistry
{
    private sealed class Registration
    {
        public WeakReference<object>? OwnerItem;
        public bool IsInsideSimpleKerning;
    }

    private static readonly ConditionalWeakTable<VariableFontEffect, Registration> Table = new();

    public static void Register(VariableFontEffect effect, object? ownerItem, bool isInsideSimpleKerning)
    {
        Registration reg = Table.GetOrCreateValue(effect);
        lock (reg)
        {
            if (ownerItem != null)
                reg.OwnerItem = new WeakReference<object>(ownerItem);
            reg.IsInsideSimpleKerning = isInsideSimpleKerning;
        }
    }

    public static bool TryGet(VariableFontEffect effect, out object? ownerItem, out bool isInsideSimpleKerning)
    {
        ownerItem = null;
        isInsideSimpleKerning = false;
        if (!Table.TryGetValue(effect, out Registration? reg))
            return false;

        lock (reg)
        {
            if (reg.OwnerItem != null)
                reg.OwnerItem.TryGetTarget(out ownerItem);
            isInsideSimpleKerning = reg.IsInsideSimpleKerning;
            return true;
        }
    }
}
