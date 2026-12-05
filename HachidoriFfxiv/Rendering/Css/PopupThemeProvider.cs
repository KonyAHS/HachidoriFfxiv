using System.IO.Compression;
using HachidoriFfxiv.Hachidori;

namespace HachidoriFfxiv.Rendering.Css;

/// <summary>Keeps <see cref="PopupTheme.Current"/> synchronized with Hachidori's theme, variant, opacity, and custom CSS.</summary>
public sealed partial class PopupThemeProvider(Configuration config, HachidoriService service)
{
    public static readonly string[] Renderers = ["default", "nazeka", "plain", "jl", "bee", "crystal"];
    public static readonly string[] Variants = ["auto", "grey", "beige", "blue"];

    [GeneratedRegex(@":host\(\[data-hoshidicts-theme=""([a-z0-9-]+)""\]\)")]
    private static partial Regex PaletteRegex();

    private readonly record struct InputKey(
        object? Snapshot, bool Follow, bool ApplyCustom, bool FollowOpacity, float Alpha,
        string ThemeOverride, string VariantOverride, string ExtraCss);

    private readonly Dictionary<string, string> sheets = new();
    private InputKey? lastInputs;
    private string? key, computedKey, computingKey;
    private Task<PopupTheme>? computing;
    private IReadOnlyList<string>? palettes;

    public string? Error { get; private set; }
    public IReadOnlyList<string> Palettes => palettes ??= PaletteRegex().Matches(Sheet("default")).Select(m => m.Groups[1].Value).Distinct().ToList();

    public void Update()
    {
        ApplyFinished();
        if (!config.FollowHachidoriTheme)
        {
            lastInputs = null;
            if (key != "plugin") { key = computedKey = "plugin"; PopupTheme.Current = PopupTheme.PluginDefault(); Error = null; }
            return;
        }
        var current = new InputKey(service.Snapshot, config.FollowHachidoriTheme, config.ApplyHachidoriCustomCss,
            config.FollowHachidoriOpacity, config.PopupBackgroundAlpha, config.HachidoriThemeOverride, config.HachidoriVariantOverride, config.ExtraPopupCss);
        if (lastInputs == current) return;
        lastInputs = current;

        var theme = config.HachidoriThemeOverride.Length > 0 ? config.HachidoriThemeOverride : service.OptionString("popupTheme", "default");
        var variant = config.HachidoriVariantOverride.Length > 0 ? config.HachidoriVariantOverride : service.OptionString("popupThemeVariant", "auto");
        var renderer = Renderers.Contains(theme) ? theme : "default";
        if (renderer == "crystal" && variant == "auto") variant = "grey";
        var opacity = (float)Math.Clamp(config.FollowHachidoriOpacity ? service.OptionNumber("popupOpacityPercent", 85) : config.PopupBackgroundAlpha * 100, 0, 100);
        var custom = (config.ApplyHachidoriCustomCss ? CustomCss() : "") + "\n" + config.ExtraPopupCss;

        key = $"{renderer}\u0001{theme}\u0001{variant}\u0001{opacity}\u0001{custom}";
        if (key == computedKey || key == computingKey || computing is { IsCompleted: false }) return;
        computingKey = key;
        var input = new PopupThemeEngine.Input(renderer, theme, variant, Sheet(renderer), custom, opacity);
        computing = Task.Run(() => PopupThemeEngine.Compute(input));
    }

    private void ApplyFinished()
    {
        if (computing is not { IsCompleted: true } done) return;
        var finishedKey = computingKey;
        computing = null; computingKey = null;
        if (!config.FollowHachidoriTheme) return;
        if (done.IsCompletedSuccessfully) { PopupTheme.Current = done.Result; Error = null; }
        else
        {
            var ex = done.Exception?.GetBaseException();
            Error = ex?.Message;
            if (ex is not null) DiagnosticLog.Fault("theme", ex, "Could not apply the Hachidori popup theme");
            PopupTheme.Current = PopupTheme.PluginDefault();
        }
        computedKey = finishedKey;
        if (key != computedKey) lastInputs = null;
    }

    private string CustomCss()
    {
        var sb = new StringBuilder();
        foreach (var script in (service.Options["userScripts"] as JsonArray ?? []).OfType<JsonObject>())
            if (JsonUtil.Bool(script["enabled"]) && JsonUtil.OptStr(script["css"]) is { } text) sb.AppendLine(text);
        sb.AppendLine(service.OptionString("customPopupCss", ""));
        return sb.ToString();
    }

    private string Sheet(string renderer)
    {
        lock (sheets)
        {
            if (sheets.TryGetValue(renderer, out var css)) return css;
            using var stream = typeof(PopupThemeProvider).Assembly.GetManifestResourceStream($"HachidoriFfxiv.Themes.{renderer}.css.deflate");
            if (stream is null) css = "";
            else
            {
                using var inflate = new DeflateStream(stream, CompressionMode.Decompress);
                using var reader = new StreamReader(inflate, Encoding.UTF8);
                css = reader.ReadToEnd();
            }
            return sheets[renderer] = css;
        }
    }
}
