using System;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using HarmonyLib;
using VariableFontEffect.Patches;
using YukkuriMovieMaker.Plugin;

namespace VariableFontEffect;

/// <summary>
/// バリアブルフォントプラグインのエントリポイント。
/// </summary>
public class VariableFontPlugin : IPlugin
{
    internal const string HarmonyId = "com.panko200.VariableFontEffect";
    private static bool _initialized;
    private static Harmony? _harmony;

    internal static Harmony? HarmonyInstance => _harmony;

    public string Name => "バリアブルフォント";

    static VariableFontPlugin()
    {
        EnsureInitialized();
    }

    public static void EnsureInitialized()
    {
        if (_initialized)
            return;

        _initialized = true;
        try
        {
            _harmony = new Harmony(HarmonyId);
            VariableFontPatches.Apply(_harmony);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[VariableFontEffect][VariableFont] Initialization error: {ex}");
            try
            {
                YukkuriMovieMaker.Commons.Log.Default.Write("[VariableFontEffect] Initialization error", ex);
            }
            catch
            {
            }
            MessageBox.Show(
                $"バリアブルフォントプラグインの初期化に失敗しました:\n{ex.Message}",
                "VariableFontEffect VariableFont Plugin",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }
}
