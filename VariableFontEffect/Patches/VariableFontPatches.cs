using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using VariableFontEffect.DirectWrite;
using VariableFontEffect.Effect;
using VfEffect = VariableFontEffect.Effect.VariableFontEffect;
using Vortice.DirectWrite;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace VariableFontEffect.Patches;

/// <summary>
/// YMM4 の EffectedItemSource.Update / TextSource.Update / JimakuSource.Update に Harmony パッチを適用し、
/// バリアブルフォント（単体全体適用および簡易カーニング連携の1文字単位適用）をネイティブテキスト描画へ反映する。
/// </summary>
internal static class VariableFontPatches
{
    public const int ExpectedPatchCount = 3;

    private sealed class SourceVariableState
    {
        public VariableFontEvalState? LastAppliedState;
    }

    private sealed class EisCallFrame
    {
        public object? Source;
        public bool SourceUpdateHit;
    }

    private static readonly ConditionalWeakTable<object, SourceVariableState> SourceStates = new();
    private static readonly object PatchLock = new();

    [ThreadStatic]
    private static Stack<IReadOnlyList<TimeSourceAndEffectPairLike>?>? _parentEffectsStack;

    [ThreadStatic]
    private static Stack<EisCallFrame>? _eisFrameStack;

    [ThreadStatic]
    private static Stack<object?>? _sourceInstanceStack;

    [ThreadStatic]
    private static Stack<VariableFontEvalState?>? _activeStateStack;

    private static Harmony? _harmony;

    private static bool _loggedPatchFailure;
    private static bool _loggedTextSourcePrefixError;
    private static bool _loggedJimakuSourcePrefixError;
    private static bool _loggedReplaceFormatError;
    private static bool _loggedRubyError;
    private static bool _loggedApplyPostLayoutError;

    private static long _eisUpdateHits;
    private static long _sourceUpdateHits;
    private static long _processorUpdateHits;
    private static long _lastEisHitsAtProcUpdate;
    private static long _lastWatchdogTickMs;
    private static int _watchdogAttempts;

    private static Type? _effectedItemSourceType;
    private static PropertyInfo? _effectedParentEffectsProp;
    private static PropertyInfo? _effectedSourceProp;

    private static Type? _pairType;
    private static PropertyInfo? _pairTimeSourceProp;
    private static PropertyInfo? _pairEffectItemProp;

    private static Type? _textSourceType;
    private static FieldInfo? _textItemField;
    private static FieldInfo? _textFactoryField;
    private static FieldInfo? _textDisposerField;
    private static FieldInfo? _textFormatField;
    private static FieldInfo? _textFgRendererField;
    private static FieldInfo? _textBgRendererField;
    private static FieldInfo? _textLayoutField;
    private static FieldInfo? _textLayoutPosField;
    private static FieldInfo? _textLayoutDescField;
    private static FieldInfo? _textDecorationsField;

    private static Type? _jimakuSourceType;
    private static FieldInfo? _jimakuItemField;
    private static FieldInfo? _jimakuFpsField;
    private static FieldInfo? _jimakuFactoryField;
    private static FieldInfo? _jimakuDisposerField;
    private static FieldInfo? _jimakuFormatField;
    private static FieldInfo? _jimakuFgRendererField;
    private static FieldInfo? _jimakuBgRendererField;
    private static FieldInfo? _jimakuLayoutField;
    private static FieldInfo? _jimakuLayoutPosField;
    private static FieldInfo? _jimakuLayoutDescField;
    private static FieldInfo? _jimakuDecorationsField;

    private static PropertyInfo? _rendererTextFormatProp;

    private static Type? _textLayoutDescType;
    private static PropertyInfo? _tldTextProp;
    private static PropertyInfo? _tldFixedTextProp;
    private static PropertyInfo? _tldLineHeightProp;

    private static Type? _rubyHelperType;
    private static Type? _rubyDrawTaskType;
    private static PropertyInfo? _rubyLayoutProp;

    private static bool _applied;

    public static int PatchedCount { get; private set; }

    public static void Apply(Harmony harmony)
    {
        lock (PatchLock)
        {
            _harmony = harmony;
            if (_applied)
                return;

            ResolveTypesAndMembers();
            PatchedCount = ApplyPatchesLocked(harmony);
            _applied = true;
            Debug.WriteLine($"[VariableFontEffect][VariableFont] Applied {PatchedCount}/{ExpectedPatchCount} Harmony patches.");
        }
    }

    private static IEnumerable<MethodBase?> EnumeratePatchTargets()
    {
        yield return _effectedItemSourceType?.GetMethod("Update", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        yield return _textSourceType?.GetMethod("Update", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        yield return _jimakuSourceType?.GetMethod("Update", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    }

    private static int ApplyPatchesLocked(Harmony harmony)
    {
        int patched = 0;

        patched += PatchMethod(
            harmony,
            _effectedItemSourceType?.GetMethod("Update", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
            prefix: nameof(EffectedItemSource_Update_Prefix),
            finalizer: nameof(EffectedItemSource_Update_Finalizer));

        patched += PatchMethod(
            harmony,
            _textSourceType?.GetMethod("Update", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
            prefix: nameof(TextSource_Update_Prefix),
            transpiler: nameof(Source_Update_Transpiler),
            finalizer: nameof(Source_Update_Finalizer));

        patched += PatchMethod(
            harmony,
            _jimakuSourceType?.GetMethod("Update", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
            prefix: nameof(JimakuSource_Update_Prefix),
            transpiler: nameof(Source_Update_Transpiler),
            finalizer: nameof(Source_Update_Finalizer));

        return patched;
    }

    private static void ResolveTypesAndMembers()
    {
        _effectedItemSourceType = AccessTools.TypeByName("YukkuriMovieMaker.Player.Video.EffectedItemSource, YukkuriMovieMaker");
        _effectedParentEffectsProp = _effectedItemSourceType?.GetProperty("ParentEffects", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        _effectedSourceProp = _effectedItemSourceType?.GetProperty("Source", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        _pairType = AccessTools.TypeByName("YukkuriMovieMaker.Player.Video.TimeSourceAndEffectPair, YukkuriMovieMaker");
        _pairTimeSourceProp = _pairType?.GetProperty("TimeSource", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        _pairEffectItemProp = _pairType?.GetProperty("EffectItem", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        _textSourceType = AccessTools.TypeByName("YukkuriMovieMaker.Player.Video.Items.TextSource, YukkuriMovieMaker");
        if (_textSourceType != null)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            _textItemField = _textSourceType.GetField("item", flags);
            _textFactoryField = _textSourceType.GetField("factory", flags);
            _textDisposerField = _textSourceType.GetField("disposer", flags);
            _textFormatField = _textSourceType.GetField("textFormat", flags);
            _textFgRendererField = _textSourceType.GetField("customTextForegroundRenderer", flags);
            _textBgRendererField = _textSourceType.GetField("customTextBackgroundRenderer", flags);
            _textLayoutField = _textSourceType.GetField("textLayout", flags);
            _textLayoutPosField = _textSourceType.GetField("textLayoutPosition", flags);
            _textLayoutDescField = _textSourceType.GetField("textLayoutDescription", flags);
            _textDecorationsField = _textSourceType.GetField("decorations", flags);
        }

        _jimakuSourceType = AccessTools.TypeByName("YukkuriMovieMaker.Player.Video.Items.JimakuSource, YukkuriMovieMaker");
        if (_jimakuSourceType != null)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            _jimakuItemField = _jimakuSourceType.GetField("item", flags);
            _jimakuFpsField = _jimakuSourceType.GetField("fps", flags);
            _jimakuFactoryField = _jimakuSourceType.GetField("factory", flags);
            _jimakuDisposerField = _jimakuSourceType.GetField("disposer", flags);
            _jimakuFormatField = _jimakuSourceType.GetField("textFormat", flags);
            _jimakuFgRendererField = _jimakuSourceType.GetField("customTextForegroundRenderer", flags);
            _jimakuBgRendererField = _jimakuSourceType.GetField("customTextBackgroundRenderer", flags);
            _jimakuLayoutField = _jimakuSourceType.GetField("textLayout", flags);
            _jimakuLayoutPosField = _jimakuSourceType.GetField("textLayoutPosition", flags);
            _jimakuLayoutDescField = _jimakuSourceType.GetField("textLayoutDescription", flags);
            _jimakuDecorationsField = _jimakuSourceType.GetField("decorations", flags);
        }

        _rendererTextFormatProp = _textFgRendererField?.FieldType.GetProperty(
            "TextFormat",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy);

        _textLayoutDescType = AccessTools.TypeByName("YukkuriMovieMaker.Player.Video.Items.Text.TextLayoutDescription, YukkuriMovieMaker");
        if (_textLayoutDescType != null)
        {
            _tldTextProp = _textLayoutDescType.GetProperty("Text", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            _tldFixedTextProp = _textLayoutDescType.GetProperty("FixedText", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            _tldLineHeightProp = _textLayoutDescType.GetProperty("LineHeight", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        }

        _rubyHelperType = AccessTools.TypeByName("YukkuriMovieMaker.Player.Video.Items.Text.RubyHelper, YukkuriMovieMaker");
        _rubyDrawTaskType = AccessTools.TypeByName("YukkuriMovieMaker.Player.Video.Items.Text.RubyDrawTask, YukkuriMovieMaker");
        _rubyLayoutProp = _rubyDrawTaskType?.GetProperty("RubyLayout", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    }

    private static int PatchMethod(
        Harmony harmony,
        MethodBase? target,
        string? prefix = null,
        string? postfix = null,
        string? transpiler = null,
        string? finalizer = null)
    {
        if (target == null)
        {
            LogOnce(ref _loggedPatchFailure, $"[VariableFontEffect][VariableFont] Target method not found for {prefix ?? postfix ?? transpiler ?? finalizer}");
            return 0;
        }

        try
        {
            HarmonyMethod? pre = prefix != null
                ? new HarmonyMethod(typeof(VariableFontPatches).GetMethod(prefix, BindingFlags.Static | BindingFlags.NonPublic))
                : null;
            HarmonyMethod? post = postfix != null
                ? new HarmonyMethod(typeof(VariableFontPatches).GetMethod(postfix, BindingFlags.Static | BindingFlags.NonPublic))
                : null;
            HarmonyMethod? trans = transpiler != null
                ? new HarmonyMethod(typeof(VariableFontPatches).GetMethod(transpiler, BindingFlags.Static | BindingFlags.NonPublic))
                : null;
            HarmonyMethod? fin = finalizer != null
                ? new HarmonyMethod(typeof(VariableFontPatches).GetMethod(finalizer, BindingFlags.Static | BindingFlags.NonPublic))
                : null;

            harmony.Patch(target, prefix: pre, postfix: post, transpiler: trans, finalizer: fin);
            return 1;
        }
        catch (Exception ex)
        {
            LogOnce(ref _loggedPatchFailure, $"[VariableFontEffect][VariableFont] Patch failed on {target.DeclaringType?.Name}.{target.Name}", ex);
            return 0;
        }
    }

    // ── EffectedItemSource.Update ─────────────────────────────────────────────────

    private static object? SafeGetProperty(PropertyInfo? prop, object instance)
    {
        if (prop == null)
            return null;
        try
        {
            return prop.GetValue(instance);
        }
        catch
        {
            return null;
        }
    }

    private static void EffectedItemSource_Update_Prefix(object __instance)
    {
        Interlocked.Increment(ref _eisUpdateHits);
        (_eisFrameStack ??= new Stack<EisCallFrame>()).Push(new EisCallFrame
        {
            Source = SafeGetProperty(_effectedSourceProp, __instance),
            SourceUpdateHit = false
        });
        (_parentEffectsStack ??= new Stack<IReadOnlyList<TimeSourceAndEffectPairLike>?>()).Push(VariableFontRenderContext.CurrentParentEffects);
        try
        {
            if (_effectedParentEffectsProp?.GetValue(__instance) is IEnumerable parentEffects &&
                _pairTimeSourceProp != null &&
                _pairEffectItemProp != null)
            {
                var list = new List<TimeSourceAndEffectPairLike>();
                foreach (object? pair in parentEffects)
                {
                    if (pair == null)
                        continue;
                    if (_pairTimeSourceProp.GetValue(pair) is IItem ts &&
                        _pairEffectItemProp.GetValue(pair) is object eff)
                    {
                        list.Add(new TimeSourceAndEffectPairLike(ts, eff));
                    }
                }
                VariableFontRenderContext.CurrentParentEffects = list.Count > 0 ? list : null;
            }
            else
            {
                VariableFontRenderContext.CurrentParentEffects = null;
            }
        }
        catch
        {
            VariableFontRenderContext.CurrentParentEffects = null;
        }
    }

    private static void EffectedItemSource_Update_Finalizer()
    {
        if (_eisFrameStack != null && _eisFrameStack.Count > 0)
            _eisFrameStack.Pop();

        VariableFontRenderContext.CurrentParentEffects = _parentEffectsStack != null && _parentEffectsStack.Count > 0
            ? _parentEffectsStack.Pop()
            : null;
    }

    // ── Watchdog ──────────────────────────────────────────────────────────────────

    internal static void OnPassThroughProcessorUpdate(VfEffect effect, EffectDescription desc)
    {
        long procHits = Interlocked.Increment(ref _processorUpdateHits);
        EisCallFrame? frame = _eisFrameStack != null && _eisFrameStack.Count > 0 ? _eisFrameStack.Peek() : null;

        if (!effect.IsEnabled)
            return;

        long eisHits = Interlocked.Read(ref _eisUpdateHits);
        long prevEisHits = Interlocked.Exchange(ref _lastEisHitsAtProcUpdate, eisHits);

        if (frame != null &&
            frame.Source != null &&
            (frame.Source.GetType() == _textSourceType || frame.Source.GetType() == _jimakuSourceType) &&
            !frame.SourceUpdateHit)
        {
            TrySelfHealPatches($"Source.Update bypassed inside EffectedItemSource.Update (src={frame.Source.GetType().Name})");
        }
        else if (frame == null && procHits >= 2 && eisHits == prevEisHits)
        {
            TrySelfHealPatches($"EffectedItemSource.Update bypassed (frame==null, eisHits={eisHits}, procHits={procHits})");
        }
    }

    private static void TrySelfHealPatches(string reason)
    {
        long now = Environment.TickCount64;
        lock (PatchLock)
        {
            if (_watchdogAttempts >= 5 || now - _lastWatchdogTickMs < 2000)
                return;

            _lastWatchdogTickMs = now;
            _watchdogAttempts++;

            try
            {
                Harmony harmony = _harmony ?? VariableFontPlugin.HarmonyInstance ?? new Harmony(VariableFontPlugin.HarmonyId);
                _harmony = harmony;
                ResolveTypesAndMembers();

                foreach (MethodBase? target in EnumeratePatchTargets())
                {
                    if (target == null)
                        continue;
                    try
                    {
                        harmony.Unpatch(target, HarmonyPatchType.All, VariableFontPlugin.HarmonyId);
                    }
                    catch
                    {
                    }
                }

                PatchedCount = ApplyPatchesLocked(harmony);
                string msg = $"[VariableFontEffect] Watchdog re-applied patches (attempt={_watchdogAttempts}, reason={reason}, patched={PatchedCount}/{ExpectedPatchCount})";
                Debug.WriteLine(msg);
                try
                {
                    Log.Default.Write(msg);
                }
                catch
                {
                }
            }
            catch (Exception ex)
            {
                string errMsg = $"[VariableFontEffect] Watchdog re-patch failed: {ex.Message}";
                Debug.WriteLine(errMsg);
                try
                {
                    Log.Default.Write(errMsg, ex);
                }
                catch
                {
                }
            }
        }
    }

    // ── TextSource / JimakuSource Update ──────────────────────────────────────────

    private static void EnterSourceUpdateContext(object __instance)
    {
        Interlocked.Increment(ref _sourceUpdateHits);
        if (_eisFrameStack != null && _eisFrameStack.Count > 0)
            _eisFrameStack.Peek().SourceUpdateHit = true;

        (_sourceInstanceStack ??= new Stack<object?>()).Push(VariableFontRenderContext.CurrentSourceInstance);
        VariableFontRenderContext.CurrentSourceInstance = __instance;
        (_activeStateStack ??= new Stack<VariableFontEvalState?>()).Push(VariableFontRenderContext.CurrentActiveState);
    }

    private static void TextSource_Update_Prefix(
        object __instance,
        TimelineItemSourceDescription __0)
    {
        EnterSourceUpdateContext(__instance);

        try
        {
            if (_textItemField?.GetValue(__instance) is not TextItem item)
            {
                VariableFontRenderContext.CurrentActiveState = null;
                return;
            }

            int fps = __0.FPS;
            long frame = YukkuriMovieMaker.Commons.FrameTime.TimeToFrame(__0.ItemPosition.Time, fps);
            long timelineFrame = YukkuriMovieMaker.Commons.FrameTime.TimeToFrame(__0.TimelinePosition.Time, fps);
            double fontSize = Math.Max(1.0, item.FontSize.GetValue(frame, item.Length, fps));

            VariableFontEvalState? currentState = EvaluateEffectState(
                item.VideoEffects,
                item,
                frame,
                item.Length,
                timelineFrame,
                fps,
                item.Font,
                fontSize,
                item.BasePoint,
                item.Bold,
                item.Italic);

            InvalidateFormatIfChanged(__instance, currentState, _textDisposerField, _textFormatField);
            VariableFontRenderContext.CurrentActiveState = currentState;
        }
        catch (Exception ex)
        {
            LogOnce(ref _loggedTextSourcePrefixError, "[VariableFontEffect][VariableFont] TextSource Prefix error", ex);
            VariableFontRenderContext.CurrentActiveState = null;
        }
    }

    private static void JimakuSource_Update_Prefix(
        object __instance,
        TimelineItemSourceDescription __0)
    {
        EnterSourceUpdateContext(__instance);

        try
        {
            if (_jimakuItemField?.GetValue(__instance) is not VoiceItem item)
            {
                VariableFontRenderContext.CurrentActiveState = null;
                return;
            }

            if (item.JimakuVisibility == JimakuVisibility.Hidden ||
                item.Character == null ||
                (item.JimakuVisibility == JimakuVisibility.UseCharacterSetting && !item.Character.IsJimakuVisible))
            {
                VariableFontRenderContext.CurrentActiveState = null;
                return;
            }

            int fps = _jimakuFpsField?.GetValue(__instance) is int f && f > 0 ? f : __0.FPS;
            long frame = YukkuriMovieMaker.Commons.FrameTime.TimeToFrame(__0.ItemPosition.Time, fps);
            long timelineFrame = YukkuriMovieMaker.Commons.FrameTime.TimeToFrame(__0.TimelinePosition.Time, fps);
            bool isCustom = item.JimakuVisibility == JimakuVisibility.Custom;

            string fontName = isCustom ? item.Font : item.Character.Font;
            bool isBold = isCustom ? item.Bold : item.Character.Bold;
            bool isItalic = isCustom ? item.Italic : item.Character.Italic;
            double fontSize = isCustom
                ? Math.Max(1.0, item.FontSize.GetValue(frame, item.Length, fps))
                : Math.Max(1.0, item.Character.FontSize.GetValue(frame, item.Length, fps));
            BasePoint basePoint = isCustom ? item.BasePoint : item.Character.BasePoint;

            ImmutableList<IVideoEffect> videoEffects = ((IVideoItem)item).VideoEffects;

            VariableFontEvalState? currentState = EvaluateEffectState(
                videoEffects,
                item,
                frame,
                item.Length,
                timelineFrame,
                fps,
                fontName,
                fontSize,
                basePoint,
                isBold,
                isItalic);

            InvalidateFormatIfChanged(__instance, currentState, _jimakuDisposerField, _jimakuFormatField);
            VariableFontRenderContext.CurrentActiveState = currentState;
        }
        catch (Exception ex)
        {
            LogOnce(ref _loggedJimakuSourcePrefixError, "[VariableFontEffect][VariableFont] JimakuSource Prefix error", ex);
            VariableFontRenderContext.CurrentActiveState = null;
        }
    }

    private static void Source_Update_Finalizer()
    {
        VariableFontRenderContext.CurrentActiveState = _activeStateStack != null && _activeStateStack.Count > 0
            ? _activeStateStack.Pop()
            : null;

        VariableFontRenderContext.CurrentSourceInstance = _sourceInstanceStack != null && _sourceInstanceStack.Count > 0
            ? _sourceInstanceStack.Pop()
            : null;
    }

    private static IEnumerable<CodeInstruction> Source_Update_Transpiler(
        IEnumerable<CodeInstruction> instructions,
        MethodBase original)
    {
        MethodInfo onAfterUpdateResource = typeof(VariableFontPatches).GetMethod(
            nameof(OnAfterUpdateResource),
            BindingFlags.Static | BindingFlags.NonPublic)!;
        MethodInfo onAfterPrepareRuby = typeof(VariableFontPatches).GetMethod(
            nameof(OnAfterPrepareRubyDrawTasks),
            BindingFlags.Static | BindingFlags.NonPublic)!;

        int updateResInjected = 0;
        int rubyInjected = 0;

        foreach (CodeInstruction code in instructions)
        {
            yield return code;

            if ((code.opcode == OpCodes.Call || code.opcode == OpCodes.Callvirt) &&
                code.operand is MethodInfo mi)
            {
                if (mi.Name == "UpdateResource" &&
                    mi.ReturnType == typeof(bool) &&
                    (mi.DeclaringType == _textSourceType || mi.DeclaringType == _jimakuSourceType))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Call, onAfterUpdateResource);
                    updateResInjected++;
                }
                else if (mi.Name == "PrepareRubyDrawTasks" &&
                         mi.DeclaringType == _rubyHelperType)
                {
                    yield return new CodeInstruction(OpCodes.Dup);
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Call, onAfterPrepareRuby);
                    rubyInjected++;
                }
            }
        }

        if (updateResInjected != 1)
        {
            LogOnce(
                ref _loggedPatchFailure,
                $"[VariableFontEffect][VariableFont] Transpiler injected {updateResInjected} UpdateResource hooks (expected 1) on {original.DeclaringType?.Name}.{original.Name}");
        }
    }

    private static bool OnAfterUpdateResource(bool updated, object sourceInstance)
    {
        if (!updated)
            return false;

        VariableFontEvalState? state = VariableFontRenderContext.CurrentActiveState;
        if (state == null)
            return true;

        Type sourceType = sourceInstance.GetType();
        FieldInfo? factoryField;
        FieldInfo? disposerField;
        FieldInfo? formatField;
        FieldInfo? fgRendererField;
        FieldInfo? bgRendererField;
        FieldInfo? layoutField;
        FieldInfo? layoutPosField;
        FieldInfo? layoutDescField;
        FieldInfo? decorationsField;

        if (sourceType == _textSourceType)
        {
            factoryField = _textFactoryField;
            disposerField = _textDisposerField;
            formatField = _textFormatField;
            fgRendererField = _textFgRendererField;
            bgRendererField = _textBgRendererField;
            layoutField = _textLayoutField;
            layoutPosField = _textLayoutPosField;
            layoutDescField = _textLayoutDescField;
            decorationsField = _textDecorationsField;
        }
        else if (sourceType == _jimakuSourceType)
        {
            factoryField = _jimakuFactoryField;
            disposerField = _jimakuDisposerField;
            formatField = _jimakuFormatField;
            fgRendererField = _jimakuFgRendererField;
            bgRendererField = _jimakuBgRendererField;
            layoutField = _jimakuLayoutField;
            layoutPosField = _jimakuLayoutPosField;
            layoutDescField = _jimakuLayoutDescField;
            decorationsField = _jimakuDecorationsField;
        }
        else
        {
            return true;
        }

        if (state.BaseSpec != null)
        {
            ReplaceSourceTextFormat(
                sourceInstance,
                state,
                factoryField,
                disposerField,
                formatField,
                fgRendererField,
                bgRendererField);
        }

        ApplyPostLayoutAndPosition(
            sourceInstance,
            state,
            factoryField,
            formatField,
            layoutField,
            layoutPosField,
            layoutDescField,
            decorationsField);

        return true;
    }

    private static void ReplaceSourceTextFormat(
        object sourceInstance,
        VariableFontEvalState state,
        FieldInfo? factoryField,
        FieldInfo? disposerField,
        FieldInfo? formatField,
        FieldInfo? fgRendererField,
        FieldInfo? bgRendererField)
    {
        if (formatField == null || factoryField?.GetValue(sourceInstance) is not IDWriteFactory factory)
            return;

            IDWriteTextFormat? newFormat = null;
            bool collected = false;
            try
            {
                newFormat = state.CreateTextFormat(factory);
                if (newFormat == null)
                    return;

                var disposer = disposerField?.GetValue(sourceInstance) as DisposeCollector;

                if (formatField.GetValue(sourceInstance) is IDWriteTextFormat oldFormat &&
                    !ReferenceEquals(oldFormat, newFormat))
                {
                    IDWriteTextFormat? disposeTarget = oldFormat;
                    if (disposer != null)
                        disposer.RemoveAndDispose(ref disposeTarget);
                    else
                        disposeTarget.Dispose();
                }

                formatField.SetValue(sourceInstance, newFormat);
                if (disposer != null)
                {
                    disposer.Collect((IDisposable)newFormat);
                    collected = true;
                }

                if (_rendererTextFormatProp != null)
                {
                    if (fgRendererField?.GetValue(sourceInstance) is object fgRenderer)
                        _rendererTextFormatProp.SetValue(fgRenderer, newFormat);
                    if (bgRendererField?.GetValue(sourceInstance) is object bgRenderer)
                        _rendererTextFormatProp.SetValue(bgRenderer, newFormat);
                }
            }
            catch (Exception ex)
            {
                if (newFormat != null && !collected)
                    newFormat.Dispose();
                LogOnce(ref _loggedReplaceFormatError, "[VariableFontEffect][VariableFont] ReplaceSourceTextFormat error", ex);
            }
    }

    private static void OnAfterPrepareRubyDrawTasks(object? tasksObj, object sourceInstance)
    {
        if (tasksObj is not IEnumerable tasks || _rubyLayoutProp == null)
            return;

        VariableFontEvalState? state = VariableFontRenderContext.CurrentActiveState;
        if (state == null && SourceStates.TryGetValue(sourceInstance, out SourceVariableState? sourceState))
            state = sourceState.LastAppliedState;

        if (state?.BaseSpec == null || !state.BaseSpec.ApplyToRuby)
            return;

        try
        {
            Type sourceType = sourceInstance.GetType();
            FieldInfo? factoryField = sourceType == _textSourceType
                ? _textFactoryField
                : sourceType == _jimakuSourceType
                    ? _jimakuFactoryField
                    : null;
            var factory = factoryField?.GetValue(sourceInstance) as IDWriteFactory;

            foreach (object? task in tasks)
            {
                if (task == null)
                    continue;
                if (_rubyLayoutProp.GetValue(task) is IDWriteTextLayout rubyLayout)
                {
                    state.ApplyToRubyLayout(factory, rubyLayout);
                }
            }
        }
        catch (Exception ex)
        {
            LogOnce(ref _loggedRubyError, "[VariableFontEffect][VariableFont] Ruby postfix error", ex);
        }
    }

    // ── ヘルパーメソッド ──────────────────────────────────────────────────────────

    private static VariableFontEvalState? EvaluateEffectState(
        IReadOnlyList<IVideoEffect> itemEffects,
        IItem item,
        long itemFrame,
        int itemLength,
        long timelineFrame,
        int fps,
        string itemFontName,
        double fontSize,
        BasePoint basePoint,
        bool isBold,
        bool isItalic)
    {
        VfEffect? baseEffect = null;
        long baseEvalFrame = itemFrame;
        long baseEvalLength = itemLength;

        var kerningRules = new List<KerningVariableRule>();

        // 1. アイテム自身のエフェクトを走査
        ProcessEffectList(
            itemEffects,
            item,
            itemFrame,
            itemLength,
            fps,
            itemFontName,
            isBold,
            isItalic,
            ref baseEffect,
            ref baseEvalFrame,
            ref baseEvalLength,
            kerningRules);

        // 2. グループ制御等の親エフェクトを走査
        IReadOnlyList<TimeSourceAndEffectPairLike>? parentEffects = VariableFontRenderContext.CurrentParentEffects;
        if (parentEffects != null)
        {
            foreach (TimeSourceAndEffectPairLike pair in parentEffects)
            {
                if (pair.EffectItem is not IVideoEffect eff || !eff.IsEnabled)
                    continue;

                long pFrame = timelineFrame - pair.TimeSource.Frame;
                long pLength = pair.TimeSource.Length;

                ProcessSingleTopLevelEffect(
                    eff,
                    item,
                    pFrame,
                    pLength,
                    fps,
                    itemFontName,
                    isBold,
                    isItalic,
                    ref baseEffect,
                    ref baseEvalFrame,
                    ref baseEvalLength,
                    kerningRules);
            }
        }

        VariableFontFontSpec? baseSpec = baseEffect != null
            ? BuildFontSpec(baseEffect, baseEvalFrame, baseEvalLength, fps, itemFontName, isBold, isItalic)
            : null;

        if (baseSpec == null && kerningRules.Count == 0)
            return null;

        return new VariableFontEvalState(
            baseSpec,
            kerningRules,
            fontSize,
            basePoint,
            itemFontName ?? string.Empty);
    }

    private static void ProcessEffectList(
        IReadOnlyList<IVideoEffect> effects,
        IItem ownerItem,
        long evalFrame,
        long evalLength,
        int fps,
        string itemFontName,
        bool isBold,
        bool isItalic,
        ref VfEffect? baseEffect,
        ref long baseEvalFrame,
        ref long baseEvalLength,
        List<KerningVariableRule> kerningRules)
    {
        foreach (IVideoEffect eff in effects)
        {
            if (!eff.IsEnabled)
                continue;

            ProcessSingleTopLevelEffect(
                eff,
                ownerItem,
                evalFrame,
                evalLength,
                fps,
                itemFontName,
                isBold,
                isItalic,
                ref baseEffect,
                ref baseEvalFrame,
                ref baseEvalLength,
                kerningRules);
        }
    }

    private static void ProcessSingleTopLevelEffect(
        IVideoEffect eff,
        IItem ownerItem,
        long evalFrame,
        long evalLength,
        int fps,
        string itemFontName,
        bool isBold,
        bool isItalic,
        ref VfEffect? baseEffect,
        ref long baseEvalFrame,
        ref long baseEvalLength,
        List<KerningVariableRule> kerningRules)
    {
        if (eff is VfEffect vfe)
        {
            VariableFontOwnerRegistry.Register(vfe, ownerItem, isInsideSimpleKerning: false);
            if (!vfe.UseSimpleKerning)
            {
                baseEffect = vfe;
                baseEvalFrame = evalFrame;
                baseEvalLength = evalLength;
            }
            return;
        }

        if (SimpleKerningMatcher.TryExtractFilterAndEffects(eff, out SimpleKerningFilterSnapshot? filter, out IReadOnlyList<IVideoEffect> childEffects) &&
            filter != null)
        {
            var chain = new List<SimpleKerningFilterSnapshot> { filter };
            CollectKerningRules(
                childEffects,
                ownerItem,
                evalFrame,
                evalLength,
                fps,
                itemFontName,
                isBold,
                isItalic,
                chain,
                kerningRules);
        }
    }

    private static void CollectKerningRules(
        IReadOnlyList<IVideoEffect> effects,
        IItem ownerItem,
        long evalFrame,
        long evalLength,
        int fps,
        string itemFontName,
        bool isBold,
        bool isItalic,
        List<SimpleKerningFilterSnapshot> filterChain,
        List<KerningVariableRule> kerningRules)
    {
        foreach (IVideoEffect child in effects)
        {
            if (!child.IsEnabled)
                continue;

            if (child is VfEffect vfe)
            {
                VariableFontOwnerRegistry.Register(vfe, ownerItem, isInsideSimpleKerning: true);
                if (vfe.UseSimpleKerning)
                {
                    VariableFontFontSpec? spec = BuildFontSpec(vfe, evalFrame, evalLength, fps, itemFontName, isBold, isItalic);
                    if (spec != null)
                        kerningRules.Add(new KerningVariableRule(filterChain.ToArray(), spec));
                }
            }
            else if (SimpleKerningMatcher.TryExtractFilterAndEffects(child, out SimpleKerningFilterSnapshot? nestedFilter, out IReadOnlyList<IVideoEffect> nestedChildren) &&
                     nestedFilter != null)
            {
                filterChain.Add(nestedFilter);
                CollectKerningRules(
                    nestedChildren,
                    ownerItem,
                    evalFrame,
                    evalLength,
                    fps,
                    itemFontName,
                    isBold,
                    isItalic,
                    filterChain,
                    kerningRules);
                filterChain.RemoveAt(filterChain.Count - 1);
            }
        }
    }

    private static VariableFontFontSpec? BuildFontSpec(
        VfEffect effect,
        long evalFrame,
        long evalLength,
        int fps,
        string itemFontName,
        bool isBold,
        bool isItalic)
    {
        VariableFontInfo? fontInfo = effect.ResolveFontInfo(itemFontName);
        if (fontInfo == null || !fontInfo.HasVariableAxes)
            return null;

        if (!string.IsNullOrWhiteSpace(fontInfo.CustomFontFilePath) && !File.Exists(fontInfo.CustomFontFilePath))
            return null;

        var entryByTag = new Dictionary<string, VariableFontAxisEntry>(StringComparer.Ordinal);
        foreach (VariableFontAxisEntry entry in effect.Axes)
        {
            if (!string.IsNullOrEmpty(entry.Tag) && !entryByTag.ContainsKey(entry.Tag))
                entryByTag[entry.Tag] = entry;
        }

        var axisValues = new FontAxisValue[fontInfo.Axes.Count];
        bool hasOpsz = false;
        for (int i = 0; i < fontInfo.Axes.Count; i++)
        {
            VariableAxisMetadata meta = fontInfo.Axes[i];
            float val = entryByTag.TryGetValue(meta.Tag, out VariableFontAxisEntry? entry)
                ? entry.EvaluateClamped(evalFrame, evalLength, fps)
                : meta.DefaultValue;

            axisValues[i] = new FontAxisValue
            {
                AxisTag = meta.RawTag,
                Value = val
            };

            if (meta.RawTag == FontAxisTag.OpticalSize)
                hasOpsz = true;
        }

        return new VariableFontFontSpec(
            fontInfo.TypographicFamilyName,
            fontInfo.CustomFontFilePath,
            axisValues,
            hasOpsz,
            isBold,
            isItalic,
            effect.ApplyToRuby,
            effect.OverrideDecorationsFont);
    }

    private static void InvalidateFormatIfChanged(
        object sourceInstance,
        VariableFontEvalState? currentState,
        FieldInfo? disposerField,
        FieldInfo? formatField)
    {
        SourceVariableState sourceState = SourceStates.GetOrCreateValue(sourceInstance);
        if (Equals(sourceState.LastAppliedState, currentState))
            return;

        sourceState.LastAppliedState = currentState;

        if (formatField == null)
            return;

        if (formatField.GetValue(sourceInstance) is IDWriteTextFormat oldFormat)
        {
            IDWriteTextFormat? disposeTarget = oldFormat;
            if (disposerField?.GetValue(sourceInstance) is DisposeCollector disposer)
            {
                disposer.RemoveAndDispose(ref disposeTarget);
            }
            else
            {
                disposeTarget.Dispose();
            }
            formatField.SetValue(sourceInstance, null);
        }
    }

    private static PointF? ApplyPostLayoutAndPosition(
        object sourceInstance,
        VariableFontEvalState state,
        FieldInfo? factoryField,
        FieldInfo? formatField,
        FieldInfo? layoutField,
        FieldInfo? layoutPosField,
        FieldInfo? layoutDescField,
        FieldInfo? decorationsField)
    {
        try
        {
            if (formatField?.GetValue(sourceInstance) is not IDWriteTextFormat textFormat ||
                layoutField?.GetValue(sourceInstance) is not IDWriteTextLayout textLayout)
                return null;

            object? layoutDesc = layoutDescField?.GetValue(sourceInstance);
            if (layoutDesc == null)
                return null;

            var factory = factoryField?.GetValue(sourceInstance) as IDWriteFactory;
            string cleanText = _tldTextProp?.GetValue(layoutDesc) as string ?? string.Empty;
            string fixedText = _tldFixedTextProp?.GetValue(layoutDesc) as string ?? string.Empty;
            double lineHeight = _tldLineHeightProp?.GetValue(layoutDesc) is double lh ? lh : 100.0;
            IReadOnlyList<TextDecoration>? decorations = decorationsField?.GetValue(sourceInstance) as IReadOnlyList<TextDecoration>;

            PointF? updatedPos = state.ApplyToTextLayout(
                factory,
                textLayout,
                textFormat,
                cleanText,
                fixedText,
                lineHeight,
                decorations);

            if (updatedPos.HasValue && layoutPosField != null)
            {
                layoutPosField.SetValue(sourceInstance, updatedPos.Value);
            }
            return updatedPos;
        }
        catch (Exception ex)
        {
            LogOnce(ref _loggedApplyPostLayoutError, "[VariableFontEffect][VariableFont] ApplyPostLayout error", ex);
            return null;
        }
    }

    private static void LogOnce(ref bool flag, string message, Exception? ex = null)
    {
        if (flag)
            return;
        flag = true;

        string fullMsg = ex != null ? $"{message}: {ex}" : message;
        Debug.WriteLine(fullMsg);
        try
        {
            if (ex != null)
                Log.Default.Write(message, ex);
            else
                Log.Default.Write(message);
        }
        catch
        {
        }
    }
}
