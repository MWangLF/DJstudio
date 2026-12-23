using System.Globalization;
using System.Text.RegularExpressions;
using DJstudio.Core;
using DJstudio.Core.Sources;

internal static class I18nTests
{
    private static readonly Regex PlaceholderRx = new(@"\{(\d+)(?:,[^}:]+)?(?::[^}]+)?\}", RegexOptions.Compiled);

    public static void Run()
    {
        var catalogs = I18n.AllCatalogs();
        string[] codes = [I18n.Zh, I18n.En, I18n.Ja, I18n.Ko];

        foreach (var code in codes)
            Require(catalogs.TryGetValue(code, out var dict) && dict.Count > 0, $"embedded catalog '{code}' loaded");

        var zh = catalogs[I18n.Zh];

        foreach (var code in codes)
        {
            var dict = catalogs[code];
            var missing = zh.Keys.Where(k => !dict.ContainsKey(k)).ToList();
            var extra = dict.Keys.Where(k => !zh.ContainsKey(k)).ToList();
            Require(missing.Count == 0 && extra.Count == 0,
                $"'{code}' key parity with zh (missing={missing.Count}, extra={extra.Count})");

            var empty = dict.Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => kv.Key).ToList();
            Require(empty.Count == 0, $"'{code}' has no empty values (empty={empty.Count})");

            var placeholderMismatches = 0;
            var formatErrors = 0;
            foreach (var (key, value) in dict)
            {
                if (zh.TryGetValue(key, out var zhVal))
                {
                    var zhPh = ExtractPlaceholderIndices(zhVal);
                    var curPh = ExtractPlaceholderIndices(value);
                    if (!zhPh.SequenceEqual(curPh)) placeholderMismatches++;
                }

                var indices = ExtractPlaceholderIndices(value);
                if (indices.Length > 0)
                {
                    var maxIdx = indices[^1];
                    var args = new object[maxIdx + 1];
                    for (var i = 0; i < args.Length; i++) args[i] = i;
                    try { _ = string.Format(CultureInfo.InvariantCulture, value, args); }
                    catch (FormatException) { formatErrors++; }
                }
            }

            Require(placeholderMismatches == 0, $"'{code}' placeholder indices match zh (mismatches={placeholderMismatches})");
            Require(formatErrors == 0, $"'{code}' all format strings valid (errors={formatErrors})");
        }

        // Game language resolution (name, numeric fallback, unsupported -> Dalamud UI -> English).
        Require(I18n.ResolveGameLanguage("ChineseSimplified", 4) == I18n.Zh, "ChineseSimplified -> zh");
        Require(I18n.ResolveGameLanguage("ChineseTraditional", 5) == I18n.Zh, "ChineseTraditional -> zh");
        Require(I18n.ResolveGameLanguage("Japanese", 0) == I18n.Ja, "Japanese -> ja");
        Require(I18n.ResolveGameLanguage("Korean", 6) == I18n.Ko, "Korean -> ko");
        Require(I18n.ResolveGameLanguage("English", 1) == I18n.En, "English -> en");
        Require(I18n.ResolveGameLanguage("German", 2, "ja") == I18n.Ja, "German falls back to Dalamud UI");
        Require(I18n.ResolveGameLanguage("French", 3, "fr") == I18n.En, "French with unsupported UI falls back to en");
        Require(I18n.ResolveGameLanguage(null, 0) == I18n.Ja, "numeric 0 -> ja");
        Require(I18n.ResolveGameLanguage(null, 1) == I18n.En, "numeric 1 -> en");
        Require(I18n.ResolveGameLanguage(null, 4) == I18n.Zh, "numeric 4 -> zh");
        Require(I18n.ResolveGameLanguage(null, 6) == I18n.Ko, "numeric 6 -> ko");
        Require(I18n.ResolveGameLanguage(null, 7) == I18n.Zh, "numeric 7 -> zh");
        Require(I18n.ResolveGameLanguage(null, 99, "ko-KR") == I18n.Ko, "unknown numeric uses normalized UI");
        Require(I18n.ResolveGameLanguage(null, 99, null) == I18n.En, "unknown numeric with no UI defaults to en");

        // Normalization helpers.
        Require(I18n.NormalizePreference(null) == I18n.Auto && I18n.NormalizePreference("") == I18n.Auto && I18n.NormalizePreference("AUTO") == I18n.Auto,
            "NormalizePreference defaults to auto");
        Require(I18n.NormalizePreference("fr") == I18n.Auto, "NormalizePreference unknown falls back to auto");
        Require(I18n.NormalizeLanguageCode("zh-CN") == I18n.Zh && I18n.NormalizeLanguageCode("chs") == I18n.Zh, "NormalizeLanguageCode zh");
        Require(I18n.NormalizeLanguageCode("en-US") == I18n.En, "NormalizeLanguageCode en");
        Require(I18n.NormalizeLanguageCode("ja-JP") == I18n.Ja && I18n.NormalizeLanguageCode("jp") == I18n.Ja, "NormalizeLanguageCode ja");
        Require(I18n.NormalizeLanguageCode("ko-KR") == I18n.Ko && I18n.NormalizeLanguageCode("kr") == I18n.Ko, "NormalizeLanguageCode ko");

        // Runtime switching, auto follow, LanguageChanged event, and T() fallback.
        var prevPref = I18n.Preference;
        var prevDetected = I18n.DetectedGameLanguage;
        var events = 0;
        void OnChanged() => events++;
        I18n.LanguageChanged += OnChanged;
        try
        {
            I18n.Initialize(I18n.Auto, "Japanese", 0);
            Require(I18n.Preference == I18n.Auto && I18n.CurrentLanguage == I18n.Ja && I18n.DetectedGameLanguage == I18n.Ja,
                "Initialize auto follows Japanese client");
            Require(I18n.T("nav.settings") == catalogs[I18n.Ja]["nav.settings"], "T() returns Japanese text");

            events = 0;
            I18n.UpdateGameLanguage("Korean", 6);
            Require(I18n.CurrentLanguage == I18n.Ko && events == 1, "auto follows UpdateGameLanguage");

            events = 0;
            I18n.SetPreference(I18n.En);
            Require(I18n.Preference == I18n.En && I18n.CurrentLanguage == I18n.En && events == 1, "SetPreference switches explicitly");

            events = 0;
            I18n.UpdateGameLanguage("ChineseSimplified", 4);
            Require(I18n.CurrentLanguage == I18n.En && I18n.DetectedGameLanguage == I18n.Zh && events == 0,
                "explicit preference ignores UpdateGameLanguage");

            I18n.SetPreference(I18n.Auto);
            Require(I18n.CurrentLanguage == I18n.Zh, "switching back to auto uses latest detected language");
            Require(I18n.T("__missing.test.key__") == "__missing.test.key__", "missing key falls back to key name");

            // LocalizedText deferred resolution across language switches (including nested LocalizedText and Func).
            var deferred = I18n.L("action.collection_indiv");
            var nested = I18n.L("audio.single_vorbis", I18n.L("audio.src_penumbra"));
            var computed = LocalizedText.FromFunc(() => I18n.T("nav.actions"));
            Require(!deferred.IsEmpty && LocalizedText.Empty.IsEmpty, "LocalizedText IsEmpty check");
            I18n.SetPreference(I18n.Zh);
            Require(deferred.Resolve() == catalogs[I18n.Zh]["action.collection_indiv"], "LocalizedText resolves zh");
            Require(nested.Resolve().Contains(catalogs[I18n.Zh]["audio.src_penumbra"]), "Nested LocalizedText resolves zh");
            Require(computed.Resolve() == catalogs[I18n.Zh]["nav.actions"], "Func LocalizedText resolves zh");
            I18n.SetPreference(I18n.En);
            Require(deferred.Resolve() == catalogs[I18n.En]["action.collection_indiv"], "LocalizedText updates to en");
            Require(nested.Resolve().Contains(catalogs[I18n.En]["audio.src_penumbra"]), "Nested LocalizedText updates to en");
            Require(computed.Resolve() == catalogs[I18n.En]["nav.actions"], "Func LocalizedText updates to en");
        }
        finally
        {
            I18n.LanguageChanged -= OnChanged;
            I18n.Initialize(prevPref, prevDetected == I18n.Zh ? "ChineseSimplified" : prevDetected, prevDetected == I18n.Zh ? 4 : 1);
        }

        // Hover marquee animation tests (non-overflow, initial pause, ping-pong scroll, smooth exit return, text reset).
        var marquee = new TextMarqueeAnimation();
        Require(marquee.Step(hovered: true, overflow: 0f, "Short", 0.016f, 40f) == 0f, "no overflow stays at 0");
        // Initial pause holds at 0 before scrolling starts.
        for (var i = 0; i < 15; i++) marquee.Step(true, 40f, "Action Replace", 0.02f, 40f);
        Require(marquee.Offset == 0f, "marquee holds at 0 during initial pause");
        // Advance past pause and scroll forward to end.
        for (var i = 0; i < 60; i++) marquee.Step(true, 40f, "Action Replace", 0.02f, 40f);
        Require(MathF.Abs(marquee.Offset - 40f) < 0.01f, $"marquee reaches overflow end (got {marquee.Offset})");
        // Stay hovered past end pause so it scrolls back toward 0.
        for (var i = 0; i < 100; i++) marquee.Step(true, 40f, "Action Replace", 0.02f, 40f);
        Require(marquee.Offset < 39f, "marquee scrolls back after end pause");
        // Leave hover mid-scroll: smoothly returns to 0 over ReturnDuration without snapping on frame 1.
        for (var i = 0; i < 40; i++) marquee.Step(true, 40f, "Action Replace", 0.02f, 40f);
        var leaveStart = marquee.Offset;
        if (leaveStart < 5f)
        {
            marquee.Reset();
            for (var i = 0; i < 45; i++) marquee.Step(true, 40f, "Action Replace", 0.02f, 40f);
            leaveStart = marquee.Offset;
        }
        Require(leaveStart > 5f, "marquee has non-zero offset before hover exit");
        var afterOneFrame = marquee.Step(false, 40f, "Action Replace", 0.02f, 40f);
        Require(afterOneFrame > 0f && afterOneFrame < leaveStart, "hover exit eases smoothly rather than snapping");
        for (var i = 0; i < 20; i++) marquee.Step(false, 40f, "Action Replace", 0.02f, 40f);
        Require(marquee.Offset == 0f && !marquee.Active, "hover exit settles back to 0");
        // Text change (e.g. language switch) resets offset immediately.
        for (var i = 0; i < 50; i++) marquee.Step(true, 40f, "Action Replace", 0.02f, 40f);
        Require(marquee.Offset > 0f, "marquee scrolled before text switch");
        Require(marquee.Step(true, 40f, "アクション置換", 0.02f, 40f) == 0f, "text change resets marquee to 0");

        Console.WriteLine($"PASS: I18n 4-language catalogs ({zh.Count} keys), LocalizedText, marquee animation and live switching");
    }

    private static int[] ExtractPlaceholderIndices(string template)
    {
        var set = new SortedSet<int>();
        foreach (Match m in PlaceholderRx.Matches(template))
            if (int.TryParse(m.Groups[1].Value, out var idx)) set.Add(idx);
        return set.ToArray();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("I18nTests failed: " + message);
    }
}
