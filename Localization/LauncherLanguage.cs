using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Markup;

namespace Lunokub;

internal sealed record LanguageOption(string Code, string Name)
{
    public override string ToString() => Name;
}

internal static class LauncherLanguage
{
    internal static readonly LanguageOption[] Options =
    [
        new("ru", "Русский"), new("en", "English"), new("es", "Español"), new("pt-BR", "Português (Brasil)"),
        new("fr", "Français"), new("de", "Deutsch"), new("zh-CN", "简体中文"), new("ja", "日本語"),
        new("ko", "한국어"), new("tr", "Türkçe")
    ];

    private static readonly Lazy<Dictionary<string, string[]>> Catalog = new(ReadCatalog);
    internal static string Current { get; set; } = "ru";
    internal static string Normalize(string? code) => Options.FirstOrDefault(option => option.Code == code)?.Code ?? "ru";

    internal static string Text(string source)
    {
        int language = Array.FindIndex(Options, option => option.Code == Current);
        if (language <= 0 || !Catalog.Value.TryGetValue(source, out string[]? values))
            return source;
        if (language < values.Length && values[language].Length > 0)
            return values[language];
        return values.Length > 1 && values[1].Length > 0 ? values[1] : source;
    }

    private static Dictionary<string, string[]> ReadCatalog()
    {
        using var stream = typeof(LauncherLanguage).Assembly.GetManifestResourceStream("Lunokub.Assets.strings.psv")
            ?? throw new InvalidOperationException("Missing launcher language catalog.");
        using var reader = new StreamReader(stream);
        var catalog = new Dictionary<string, string[]>(StringComparer.Ordinal);
        while (reader.ReadLine() is string line)
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
                continue;
            string[] values = line.Split('|');
            catalog.Add(values[0], values);
        }
        return catalog;
    }
}

[MarkupExtensionReturnType(typeof(string))]
public sealed class LocExtension(string source) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => LauncherLanguage.Text(source);
}
