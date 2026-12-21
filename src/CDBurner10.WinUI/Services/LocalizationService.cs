using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Dvd;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace CDBurner10.WinUI.Services;

/// <summary>
/// Instant runtime localization service for CDBurner10.
/// Supports English (default) plus German (de-DE), Czech (cs-CZ), Polish (pl-PL),
/// Slovak (sk-SK), and Spanish (es-ES). Translates both programmatic strings (Loc.T)
/// and live WinUI 3 visual trees losslessly without requiring an app restart.
/// </summary>
public sealed class LocalizationService
{
    public static LocalizationService Current { get; } = new();

    public static readonly string[] SupportedCultures =
    [
        "en-US",
        "de-DE",
        "cs-CZ",
        "pl-PL",
        "sk-SK",
        "es-ES"
    ];

    private sealed class TrackedText
    {
        public string Original { get; set; } = string.Empty;
        public string LastWritten { get; set; } = string.Empty;
    }

    private static readonly ConditionalWeakTable<DependencyObject, Dictionary<string, TrackedText>> Originals = new();
    private static readonly ConditionalWeakTable<ListViewBase, object?> HookedListViews = new();

    private Dictionary<string, string> _activeMap = new(StringComparer.Ordinal);
    private string _currentCulture = "en-US";

    public string CurrentCulture => _currentCulture;

    public event EventHandler? LanguageChanged;

    private LocalizationService() { }

    /// <summary>
    /// Resolves an AppSettings.AppLanguage tag ("", "de-DE", "cs-CZ", etc.) to one of the supported cultures.
    /// </summary>
    public static string ResolveCulture(string? configuredLanguage)
    {
        if (!string.IsNullOrWhiteSpace(configuredLanguage))
        {
            var match = MatchSupported(configuredLanguage.Trim());
            if (match is not null) return match;
        }

        var sys = CultureInfo.CurrentUICulture.Name;
        return MatchSupported(sys) ?? "en-US";
    }

    private static string? MatchSupported(string code)
    {
        foreach (var c in SupportedCultures)
        {
            if (c.Equals(code, StringComparison.OrdinalIgnoreCase))
                return c;
        }

        string twoLetter = code.Length >= 2 ? code[..2].ToLowerInvariant() : code.ToLowerInvariant();
        return twoLetter switch
        {
            "de" => "de-DE",
            "cs" => "cs-CZ",
            "pl" => "pl-PL",
            "sk" => "sk-SK",
            "es" => "es-ES",
            "en" => "en-US",
            _ => null
        };
    }

    public void SetLanguage(string? configuredLanguage)
    {
        string resolved = ResolveCulture(configuredLanguage);
        _currentCulture = resolved;

        try
        {
            var ci = new CultureInfo(resolved);
            CultureInfo.DefaultThreadCurrentUICulture = ci;
            CultureInfo.CurrentUICulture = ci;
        }
        catch { }

        _activeMap = LoadDictionary(resolved);
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    private static Dictionary<string, string> LoadDictionary(string culture)
    {
        if (culture.Equals("en-US", StringComparison.OrdinalIgnoreCase))
            return new Dictionary<string, string>(StringComparer.Ordinal);

        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Strings", $"{culture}.json");
            if (!File.Exists(path))
                return new Dictionary<string, string>(StringComparer.Ordinal);

            string json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (parsed is not null)
                return new Dictionary<string, string>(parsed, StringComparer.Ordinal);
        }
        catch
        {
            // Fall back cleanly to English if a locale file is unreadable
        }

        return new Dictionary<string, string>(StringComparer.Ordinal);
    }

    /// <summary>
    /// Translates an English source string into the currently active language.
    /// Falls back to the original English string if no translation exists.
    /// </summary>
    public string Translate(string? englishText)
    {
        if (string.IsNullOrEmpty(englishText)) return englishText ?? string.Empty;
        if (_activeMap.Count == 0) return englishText;

        if (_activeMap.TryGetValue(englishText, out var translated) && !string.IsNullOrEmpty(translated))
            return translated;

        string trimmed = englishText.Trim();
        if (trimmed != englishText && _activeMap.TryGetValue(trimmed, out var trimmedTrans) && !string.IsNullOrEmpty(trimmedTrans))
            return trimmedTrans;

        return englishText;
    }

    /// <summary>
    /// Recursively translates a WinUI 3 visual tree (including collapsed Expanders, ComboBoxItems,
    /// NavigationViewItems, CommandBar AppBarButtons, MenuFlyouts, RadioButtons, headers, placeholders, and tooltips) losslessly.
    /// </summary>
    public void TranslateTree(DependencyObject? root)
    {
        if (root is null) return;
        TranslateTreeInternal(root, new HashSet<object>(ReferenceEqualityComparer.Instance));
    }

    private void TranslateTreeInternal(DependencyObject? root, HashSet<object> visited)
    {
        if (root is null || !visited.Add(root)) return;

        TranslateElement(root);

        // Traverse Flyouts attached to buttons or ContextFlyout attached to any UIElement
        if (root is UIElement uiElem && uiElem.ContextFlyout is FlyoutBase contextFlyout)
        {
            TranslateFlyout(contextFlyout, visited);
        }

        if (root is Button button && button.Flyout is FlyoutBase buttonFlyout)
        {
            TranslateFlyout(buttonFlyout, visited);
        }

        // Traverse logical children that may not be in the VisualTree yet (collapsed Expanders, closed ComboBoxes, NavView menus, CommandBars)
        if (root is NavigationView nav)
        {
            foreach (var item in nav.MenuItems)
            {
                if (item is DependencyObject dep) TranslateTreeInternal(dep, visited);
            }
            foreach (var item in nav.FooterMenuItems)
            {
                if (item is DependencyObject dep) TranslateTreeInternal(dep, visited);
            }
            if (nav.Content is DependencyObject navContent)
                TranslateTreeInternal(navContent, visited);
        }

        if (root is NavigationViewItem navItem)
        {
            foreach (var item in navItem.MenuItems)
            {
                if (item is DependencyObject dep) TranslateTreeInternal(dep, visited);
            }
        }

        if (root is CommandBar commandBar)
        {
            foreach (var cmd in commandBar.PrimaryCommands)
            {
                if (cmd is DependencyObject dep) TranslateTreeInternal(dep, visited);
            }
            foreach (var cmd in commandBar.SecondaryCommands)
            {
                if (cmd is DependencyObject dep) TranslateTreeInternal(dep, visited);
            }
        }

        if (root is MenuBar menuBar)
        {
            foreach (var item in menuBar.Items)
            {
                TranslateTreeInternal(item, visited);
            }
        }

        if (root is MenuBarItem menuBarItem)
        {
            foreach (var item in menuBarItem.Items)
            {
                TranslateTreeInternal(item, visited);
            }
        }

        if (root is MenuFlyout menuFlyout)
        {
            foreach (var item in menuFlyout.Items)
            {
                TranslateTreeInternal(item, visited);
            }
            return;
        }

        if (root is MenuFlyoutSubItem subItem)
        {
            foreach (var item in subItem.Items)
            {
                TranslateTreeInternal(item, visited);
            }
        }

        if (root is Expander expander)
        {
            if (expander.Header is DependencyObject headerDep) TranslateTreeInternal(headerDep, visited);
            if (expander.Content is DependencyObject contentDep) TranslateTreeInternal(contentDep, visited);
        }

        if (root is ItemsControl itemsControl)
        {
            foreach (var item in itemsControl.Items)
            {
                if (item is DependencyObject dep) TranslateTreeInternal(dep, visited);
            }
        }

        if (root is RadioButtons radioButtons)
        {
            int sel = radioButtons.SelectedIndex;
            for (int i = 0; i < radioButtons.Items.Count; i++)
            {
                if (radioButtons.Items[i] is DependencyObject dep)
                {
                    TranslateTreeInternal(dep, visited);
                }
                else if (radioButtons.Items[i] is string str && !string.IsNullOrWhiteSpace(str))
                {
                    if (TryTranslateTracked(radioButtons, $"Item[{i}]", str, out var strText))
                        radioButtons.Items[i] = strText;
                }
            }
            if (sel >= 0 && sel < radioButtons.Items.Count && radioButtons.SelectedIndex != sel)
                radioButtons.SelectedIndex = sel;
        }

        if (root is ContentControl cc && cc.Content is DependencyObject ccDep && root is not NavigationView && root is not Expander)
        {
            TranslateTreeInternal(ccDep, visited);
        }

        // VisualTreeHelper.GetChildrenCount throws ArgumentException (E_INVALIDARG) for non-UIElement DependencyObjects (e.g. FlyoutBase / MenuFlyout).
        if (root is not UIElement)
            return;

        int childCount = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < childCount; i++)
        {
            TranslateTreeInternal(VisualTreeHelper.GetChild(root, i), visited);
        }
    }

    private void TranslateFlyout(FlyoutBase flyoutBase, HashSet<object> visited)
    {
        if (flyoutBase is MenuFlyout mf)
        {
            TranslateTreeInternal(mf, visited);
        }
        else if (flyoutBase is Flyout f && f.Content is DependencyObject contentDep)
        {
            TranslateTreeInternal(contentDep, visited);
        }
    }

    private void TranslateElement(DependencyObject obj)
    {
        // ToolTip
        if (ToolTipService.GetToolTip(obj) is string tip && !string.IsNullOrWhiteSpace(tip))
        {
            if (TryTranslateTracked(obj, "ToolTip", tip, out var translated))
                ToolTipService.SetToolTip(obj, translated);
        }

        switch (obj)
        {
            case TextBlock tb when !string.IsNullOrWhiteSpace(tb.Text):
                if (TryTranslateTracked(tb, "Text", tb.Text, out var tbText))
                    tb.Text = tbText;
                break;

            case NavigationViewItem nvi when nvi.Content is string s && !string.IsNullOrWhiteSpace(s):
                if (TryTranslateTracked(nvi, "Content", s, out var nviText))
                    nvi.Content = nviText;
                break;

            case NavigationViewItemHeader nvih when nvih.Content is string s && !string.IsNullOrWhiteSpace(s):
                if (TryTranslateTracked(nvih, "Content", s, out var nvihText))
                    nvih.Content = nvihText;
                break;

            case ToggleSwitch ts:
                if (ts.Header is string tsh && !string.IsNullOrWhiteSpace(tsh) && TryTranslateTracked(ts, "Header", tsh, out var tsText))
                    ts.Header = tsText;
                if (ts.OnContent is string tson && !string.IsNullOrWhiteSpace(tson) && TryTranslateTracked(ts, "OnContent", tson, out var tsonText))
                    ts.OnContent = tsonText;
                if (ts.OffContent is string tsoff && !string.IsNullOrWhiteSpace(tsoff) && TryTranslateTracked(ts, "OffContent", tsoff, out var tsoffText))
                    ts.OffContent = tsoffText;
                break;

            case InfoBar infoBar:
                if (!string.IsNullOrWhiteSpace(infoBar.Title) && TryTranslateTracked(infoBar, "Title", infoBar.Title, out var ibTitle))
                    infoBar.Title = ibTitle;
                if (!string.IsNullOrWhiteSpace(infoBar.Message) && TryTranslateTracked(infoBar, "Message", infoBar.Message, out var ibMsg))
                    infoBar.Message = ibMsg;
                break;

            case MenuBarItem mbi when !string.IsNullOrWhiteSpace(mbi.Title):
                if (TryTranslateTracked(mbi, "Title", mbi.Title, out var mbiTitle))
                    mbi.Title = mbiTitle;
                break;

            case MenuFlyoutSubItem mfsi when !string.IsNullOrWhiteSpace(mfsi.Text):
                if (TryTranslateTracked(mfsi, "Text", mfsi.Text, out var mfsiText))
                    mfsi.Text = mfsiText;
                break;

            case MenuFlyoutItem mfi when !string.IsNullOrWhiteSpace(mfi.Text):
                if (TryTranslateTracked(mfi, "Text", mfi.Text, out var mfiText))
                    mfi.Text = mfiText;
                break;

            case AppBarButton abb:
                if (!string.IsNullOrWhiteSpace(abb.Label) && TryTranslateTracked(abb, "Label", abb.Label, out var abbLabel))
                    abb.Label = abbLabel;
                if (abb.Content is string abbContent && !string.IsNullOrWhiteSpace(abbContent) && TryTranslateTracked(abb, "Content", abbContent, out var abbContentText))
                    abb.Content = abbContentText;
                break;

            case AppBarToggleButton abtb:
                if (!string.IsNullOrWhiteSpace(abtb.Label) && TryTranslateTracked(abtb, "Label", abtb.Label, out var abtbLabel))
                    abtb.Label = abtbLabel;
                if (abtb.Content is string abtbContent && !string.IsNullOrWhiteSpace(abtbContent) && TryTranslateTracked(abtb, "Content", abtbContent, out var abtbContentText))
                    abtb.Content = abtbContentText;
                break;

            case TextBox textBox:
                if (textBox.Header is string tbh && !string.IsNullOrWhiteSpace(tbh) && TryTranslateTracked(textBox, "Header", tbh, out var tbhText))
                    textBox.Header = tbhText;
                if (!string.IsNullOrWhiteSpace(textBox.PlaceholderText) && TryTranslateTracked(textBox, "Placeholder", textBox.PlaceholderText, out var tbpText))
                    textBox.PlaceholderText = tbpText;
                break;

            case PasswordBox passwordBox:
                if (passwordBox.Header is string pbh && !string.IsNullOrWhiteSpace(pbh) && TryTranslateTracked(passwordBox, "Header", pbh, out var pbhText))
                    passwordBox.Header = pbhText;
                if (!string.IsNullOrWhiteSpace(passwordBox.PlaceholderText) && TryTranslateTracked(passwordBox, "Placeholder", passwordBox.PlaceholderText, out var pbpText))
                    passwordBox.PlaceholderText = pbpText;
                break;

            case ComboBox combo:
                if (combo.Header is string cbh && !string.IsNullOrWhiteSpace(cbh) && TryTranslateTracked(combo, "Header", cbh, out var cbhText))
                    combo.Header = cbhText;
                if (!string.IsNullOrWhiteSpace(combo.PlaceholderText) && TryTranslateTracked(combo, "Placeholder", combo.PlaceholderText, out var cbpText))
                    combo.PlaceholderText = cbpText;
                break;

            case NumberBox nb:
                if (nb.Header is string nbh && !string.IsNullOrWhiteSpace(nbh) && TryTranslateTracked(nb, "Header", nbh, out var nbhText))
                    nb.Header = nbhText;
                if (!string.IsNullOrWhiteSpace(nb.PlaceholderText) && TryTranslateTracked(nb, "Placeholder", nb.PlaceholderText, out var nbpText))
                    nb.PlaceholderText = nbpText;
                break;

            case RadioButtons rbs:
                if (rbs.Header is string rbh && !string.IsNullOrWhiteSpace(rbh) && TryTranslateTracked(rbs, "Header", rbh, out var rbhText))
                    rbs.Header = rbhText;
                break;

            case ContentDialog dlg:
                if (dlg.Title is string dt && !string.IsNullOrWhiteSpace(dt) && TryTranslateTracked(dlg, "Title", dt, out var dtText))
                    dlg.Title = dtText;
                if (!string.IsNullOrWhiteSpace(dlg.PrimaryButtonText) && TryTranslateTracked(dlg, "Primary", dlg.PrimaryButtonText, out var dpText))
                    dlg.PrimaryButtonText = dpText;
                if (!string.IsNullOrWhiteSpace(dlg.SecondaryButtonText) && TryTranslateTracked(dlg, "Secondary", dlg.SecondaryButtonText, out var dsText))
                    dlg.SecondaryButtonText = dsText;
                if (!string.IsNullOrWhiteSpace(dlg.CloseButtonText) && TryTranslateTracked(dlg, "Close", dlg.CloseButtonText, out var dcText))
                    dlg.CloseButtonText = dcText;
                break;

            case ListViewBase lvb:
                if (!HookedListViews.TryGetValue(lvb, out _))
                {
                    HookedListViews.Add(lvb, null);
                    lvb.ContainerContentChanging += (_, args) =>
                    {
                        if (!args.InRecycleQueue && args.ItemContainer is not null)
                            TranslateTree(args.ItemContainer);
                    };
                }
                break;

            case ContentControl cc when cc.Content is string s && !string.IsNullOrWhiteSpace(s):
                // Skip language selector items so native language names stay readable
                if (cc is ComboBoxItem cbi && cbi.Tag is string tag &&
                    (tag is "en-US" or "de-DE" or "cs-CZ" or "pl-PL" or "sk-SK" or "es-ES"))
                    break;
                if (TryTranslateTracked(cc, "Content", s, out var ccText))
                    cc.Content = ccText;
                break;
        }
    }

    /// <summary>
    /// Translates a UI property while preserving dynamic code-behind updates:
    /// if the element's current value differs from what LocalizationService last wrote,
    /// code-behind updated it dynamically (e.g. MediaStatusText or DiscCapacityBar), so we
    /// refresh the tracked original instead of reverting to a stale initial XAML placeholder.
    /// </summary>
    private bool TryTranslateTracked(DependencyObject obj, string propKey, string currentValue, out string result)
    {
        var dict = Originals.GetOrCreateValue(obj);
        if (!dict.TryGetValue(propKey, out var entry))
        {
            entry = new TrackedText { Original = currentValue, LastWritten = currentValue };
            dict[propKey] = entry;
        }
        else if (!string.Equals(currentValue, entry.LastWritten, StringComparison.Ordinal))
        {
            // Code-behind updated this property dynamically since we last translated it
            entry.Original = currentValue;
        }

        result = Translate(entry.Original);
        entry.LastWritten = result;
        return !string.Equals(currentValue, result, StringComparison.Ordinal);
    }
}

public static class Loc
{
    public static string T(string englishText) => LocalizationService.Current.Translate(englishText);

    public static string F(string englishFormat, params object[] args)
    {
        string template = LocalizationService.Current.Translate(englishFormat);
        try
        {
            return string.Format(template, args);
        }
        catch (FormatException)
        {
            return string.Format(englishFormat, args);
        }
    }

    public static List<CDBurner10.Core.Ripping.DvdChapterChoice> LocalizeChapterChoices(
        IReadOnlyList<CDBurner10.Core.Ripping.DvdChapterChoice> choices)
    {
        var result = new List<CDBurner10.Core.Ripping.DvdChapterChoice>(choices.Count);
        foreach (var ch in choices)
        {
            string localized;
            if (ch.Mode == CDBurner10.Core.Ripping.DvdChapterMode.EachChapterSeparately)
            {
                int paren = ch.DisplayName.IndexOf('(');
                string countStr = paren >= 0
                    ? new string(ch.DisplayName[paren..].Where(char.IsDigit).ToArray())
                    : string.Empty;
                localized = int.TryParse(countStr, out int count)
                    ? F("Each chapter separately ({0} files)", count)
                    : T(ch.DisplayName);
            }
            else if (ch.ChapterNumber > 0)
            {
                int sp = ch.DisplayName.IndexOf(" (", StringComparison.Ordinal);
                string suffix = sp >= 0 ? ch.DisplayName[sp..] : string.Empty;
                localized = F("Chapter {0}", ch.ChapterNumber) + suffix;
            }
            else
            {
                int paren = ch.DisplayName.IndexOf('(');
                string countStr = paren >= 0
                    ? new string(ch.DisplayName[paren..].Where(char.IsDigit).ToArray())
                    : string.Empty;
                localized = int.TryParse(countStr, out int count)
                    ? F("All chapters ({0})", count)
                    : T("All chapters");
            }

            result.Add(ch with { DisplayName = localized });
        }

        return result;
    }

    public static List<DriveSpeedModel> LocalizeSpeeds(IEnumerable<DriveSpeedModel> speeds) =>
        speeds.Select(s => s.SpeedKBps <= 0
            ? s with { DisplayTextOverride = T("Maximum") }
            : s).ToList();

    public static string LocalizeDvdLanguage(string? languageCode) =>
        T(DvdVideoConverter.GetLanguageName(languageCode));

    public static List<DvdAudioTrack> LocalizeAudioTracks(IEnumerable<DvdAudioTrack> tracks) =>
        tracks.Select(t =>
        {
            string lang = LocalizeDvdLanguage(t.Language);
            string chan = t.Channels switch
            {
                1 => T("Mono"),
                2 => T("Stereo"),
                6 => "5.1",
                8 => "7.1",
                > 0 => F("{0} ch", t.Channels),
                _ => T("Audio")
            };
            return t with { DisplayNameOverride = $"{lang} • {chan} {t.Codec.ToUpperInvariant()}" };
        }).ToList();

    public static List<DvdSubtitleTrack> LocalizeSubtitleTracks(IEnumerable<DvdSubtitleTrack> tracks) =>
        tracks.Select(t => t with
        {
            DisplayNameOverride = $"{LocalizeDvdLanguage(t.Language)} ({T("DVD subtitles")})"
        }).ToList();

    private static readonly (Regex Pattern, Func<Match, string> Formatter)[] DynamicStatusRules =
    [
        (new Regex(@"^Reading DVD title (\d+) \(navigated\)\.\.\. (\d+)%(?: \((\d+) bad sectors?\))?$", RegexOptions.Compiled),
            m => F("Reading DVD title {0} (navigated)... {1}%", m.Groups[1].Value, m.Groups[2].Value)
                 + (m.Groups[3].Success ? " " + F("({0} bad sector(s))", m.Groups[3].Value) : string.Empty)),
        (new Regex(@"^Reading DVD title (\d+) \((\d+) chapter\(s\)(?:, Chapter (\d+))?(?:, Angle (\d+))?\) via libdvdnav\.\.\.$", RegexOptions.Compiled),
            m => F("Reading DVD title {0} ({1} chapter(s){2}{3}) via libdvdnav...",
                m.Groups[1].Value,
                m.Groups[2].Value,
                m.Groups[3].Success ? ", " + F("Chapter {0}", m.Groups[3].Value) : string.Empty,
                m.Groups[4].Success ? ", " + F("Angle {0}", m.Groups[4].Value) : string.Empty)),
        (new Regex(@"^Testing menu button (\d+)\.\.\.$", RegexOptions.Compiled),
            m => F("Testing menu button {0}...", m.Groups[1].Value)),
        (new Regex(@"^Navigating DVD menus \(skipping pre-menu Title (\d+)\)\.\.\.$", RegexOptions.Compiled),
            m => F("Navigating DVD menus (skipping pre-menu Title {0})...", m.Groups[1].Value)),
        (new Regex(@"^Inspecting Title (\d+) streams\.\.\.$", RegexOptions.Compiled),
            m => F("Inspecting Title {0} streams...", m.Groups[1].Value)),
        (new Regex(@"^Reading multi-PGC chapter (\d+)/(\d+)(.*)$", RegexOptions.Compiled),
            m => F("Reading multi-PGC chapter {0}/{1}{2}", m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value)),
        (new Regex(@"^Starting chapter (\d+)/(\d+)\.\.\.$", RegexOptions.Compiled),
            m => F("Starting chapter {0}/{1}...", m.Groups[1].Value, m.Groups[2].Value)),
        (new Regex(@"^Reading DVD via libdvdnav\.\.\. (\d+)%$", RegexOptions.Compiled),
            m => F("Reading DVD via libdvdnav... {0}%", m.Groups[1].Value)),
        (new Regex(@"^Recognizing DVD subtitles \(([^,]+), ch (\d+)/(\d+)\)\.\.\. (\d+)/(\d+)$", RegexOptions.Compiled),
            m => F("Recognizing DVD subtitles ({0}, ch {1}/{2})... {3}/{4}", m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, m.Groups[4].Value, m.Groups[5].Value)),
        (new Regex(@"^Recognizing DVD subtitles \(([^)]+)\)\.\.\. (\d+)/(\d+)$", RegexOptions.Compiled),
            m => F("Recognizing DVD subtitles ({0})... {1}/{2}", m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value)),
        (new Regex(@"^Recognizing DVD subtitles \(([^)]+)\)\.\.\.$", RegexOptions.Compiled),
            m => F("Recognizing DVD subtitles ({0})...", m.Groups[1].Value)),
        (new Regex(@"^Reading unfinalized DVD-R from sector ([^\s.]+)\.\.\.$", RegexOptions.Compiled),
            m => F("Reading unfinalized DVD-R from sector {0}...", m.Groups[1].Value)),
        (new Regex(@"^Reading unfinalized DVD-R\.\.\. (\d+)%$", RegexOptions.Compiled),
            m => F("Reading unfinalized DVD-R... {0}%", m.Groups[1].Value)),
        (new Regex(@"^Unfinalized DVD detected — recovering raw MPEG-2 video from sector ([^\s.]+)\.\.\.$", RegexOptions.Compiled),
            m => F("Unfinalized DVD detected — recovering raw MPEG-2 video from sector {0}...", m.Groups[1].Value)),
        (new Regex(@"^Recovered ([^\s]+) MPEG-2 sectors \(([^)]+) MB\) from unfinalized DVD\.$", RegexOptions.Compiled),
            m => F("Recovered {0} MPEG-2 sectors ({1} MB) from unfinalized DVD.", m.Groups[1].Value, m.Groups[2].Value)),
        (new Regex(@"^Reading disc\.\.\. (\d+)%(.*)$", RegexOptions.Compiled),
            m => F("Reading disc... {0}%", m.Groups[1].Value) + m.Groups[2].Value),
        (new Regex(@"^Verifying\.\.\. (\d+)%$", RegexOptions.Compiled),
            m => F("Verifying... {0}%", m.Groups[1].Value)),
        (new Regex(@"^Writing image\.\.\. (\d+)%$", RegexOptions.Compiled),
            m => F("Writing image... {0}%", m.Groups[1].Value)),
        (new Regex(@"^Writing DVD-Video\.\.\. (\d+)%$", RegexOptions.Compiled),
            m => F("Writing DVD-Video... {0}%", m.Groups[1].Value)),
        (new Regex(@"^Saving UDF ISO\.\.\. (\d+)%$", RegexOptions.Compiled),
            m => F("Saving UDF ISO... {0}%", m.Groups[1].Value)),
        (new Regex(@"^Saving ISO\.\.\. (\d+)%$", RegexOptions.Compiled),
            m => F("Saving ISO... {0}%", m.Groups[1].Value)),
        (new Regex(@"^Performing secure erase\.\.\. (\d+)%$", RegexOptions.Compiled),
            m => F("Performing secure erase... {0}%", m.Groups[1].Value)),
        (new Regex(@"^Performing quick erase\.\.\. (\d+)%$", RegexOptions.Compiled),
            m => F("Performing quick erase... {0}%", m.Groups[1].Value)),
        (new Regex(@"^Preparing file system \(copy (\d+)/(\d+)\)\.\.\.$", RegexOptions.Compiled),
            m => F("Preparing file system (copy {0}/{1})...", m.Groups[1].Value, m.Groups[2].Value)),
        (new Regex(@"^Converting track (\d+)/(\d+)(.*)$", RegexOptions.Compiled),
            m => F("Converting track {0}/{1}{2}", m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value)),
        (new Regex(@"^Grabbing audio track (\d+)/(\d+)\.\.\. (\d+)%$", RegexOptions.Compiled),
            m => F("Grabbing audio track {0}/{1}... {2}%", m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value)),
        (new Regex(@"^Track (\d+) grabbed\.$", RegexOptions.Compiled),
            m => F("Track {0} grabbed.", m.Groups[1].Value)),
        (new Regex(@"^Burning audio track (\d+)/(\d+)(.*)$", RegexOptions.Compiled),
            m => F("Burning audio track {0}/{1}{2}", m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value)),
        (new Regex(@"^Encoding title (\d+)/(\d+)(.*)$", RegexOptions.Compiled),
            m => F("Encoding title {0}/{1}{2}", m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value)),
        (new Regex(@"^Authoring VIDEO_TS\.\.\. (\d+)%$", RegexOptions.Compiled),
            m => F("Authoring VIDEO_TS... {0}%", m.Groups[1].Value)),
        (new Regex(@"^Selected DVD subtitle stream \(StreamId (0x[0-9A-Fa-f]+)\) was not found in the MPEG stream(?: \(([^)]+)\))?\.$", RegexOptions.Compiled),
            m =>
            {
                if (!m.Groups[2].Success)
                    return F("Selected DVD subtitle stream (StreamId {0}) was not found in the MPEG stream.", m.Groups[1].Value);

                string rawDetail = m.Groups[2].Value;
                string detail = rawDetail.StartsWith("found: ", StringComparison.Ordinal)
                    ? F("found: {0}", rawDetail["found: ".Length..])
                    : T(rawDetail);
                return F("Selected DVD subtitle stream (StreamId {0}) was not found in the MPEG stream ({1}).", m.Groups[1].Value, detail);
            }),
        (new Regex(@"^Subtitle OCR produced no usable text cues for DVD subtitle stream (0x[0-9A-Fa-f]+) using language '([^']+)'\.$", RegexOptions.Compiled),
            m => F("Subtitle OCR produced no usable text cues for DVD subtitle stream {0} using language '{1}'.", m.Groups[1].Value, m.Groups[2].Value)),
    ];

    public static string TranslateDynamicStatus(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return string.Empty;

        string exact = T(message);
        if (!string.Equals(exact, message, StringComparison.Ordinal))
            return exact;

        foreach (var (pattern, formatter) in DynamicStatusRules)
        {
            var m = pattern.Match(message);
            if (m.Success)
                return formatter(m);
        }

        return message;
    }
}
