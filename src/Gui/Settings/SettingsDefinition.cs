using System.Text.Json;
using System.Text.Json.Serialization;
using Wpf.Ui.Controls;

namespace Gui.Settings;

internal enum SettingsItemKind
{
    Toggle, Choice, Action, Info, About, MaskedInput
}

internal sealed record SettingsDefinition
{
    public required SettingsSectionDefinition[] Sections { get; init; }

    internal static SettingsDefinition Load()
    {
        using var stream = typeof(SettingsDefinition).Assembly
            .GetManifestResourceStream("Gui.Assets.settings.json")
            ?? throw new InvalidDataException("缺少内置 Settings Definition：Assets/settings.json。");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    internal static SettingsDefinition Parse(string json)
    {
        var options = new JsonSerializerOptions {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };
        options.Converters.Add(new JsonStringEnumConverter<SettingsItemKind>(JsonNamingPolicy.CamelCase, false));
        options.Converters.Add(new JsonStringEnumConverter<SymbolRegular>(allowIntegerValues: false));
        var definition = JsonSerializer.Deserialize<SettingsDefinition>(json, options)
            ?? throw new InvalidDataException("Settings Definition 不能为空。");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var section in definition.Sections
            ?? throw new InvalidDataException("Settings Definition 缺少 sections。")) {
            if (section is null) { throw new InvalidDataException("Settings section 不能为空。"); }
            RequireId(section.Id);
            Require(section.Title, $"{section.Id}.title");
            foreach (var item in section.Items
                ?? throw new InvalidDataException($"Settings section {section.Id} 缺少 items。")) {
                if (item is null) { throw new InvalidDataException($"Settings section {section.Id} 中的 item 不能为空。"); }
                RequireId(item.Id);
                switch (item.Type) {
                    case SettingsItemKind.Toggle:
                        Require(item.Title, $"{item.Id}.title");
                        Require(item.SettingKey, $"{item.Id}.settingKey");
                        break;
                    case SettingsItemKind.Choice:
                        Require(item.Title, $"{item.Id}.title");
                        Require(item.ChoiceKey, $"{item.Id}.choiceKey");
                        break;
                    case SettingsItemKind.Action:
                        Require(item.Title, $"{item.Id}.title");
                        Require(item.ButtonText, $"{item.Id}.buttonText");
                        Require(item.ActionId, $"{item.Id}.actionId");
                        break;
                    case SettingsItemKind.Info:
                        if (string.IsNullOrWhiteSpace(item.Title) && string.IsNullOrWhiteSpace(item.Description)
                            && string.IsNullOrWhiteSpace(item.ValueKey)) {
                            throw new InvalidDataException($"Settings info {item.Id} 缺少展示内容。");
                        }
                        break;
                    case SettingsItemKind.MaskedInput:
                        Require(item.Title, $"{item.Id}.title");
                        Require(item.InputKey, $"{item.Id}.inputKey");
                        if (item.LinkText is not null || item.LinkUrl is not null) {
                            Require(item.LinkText, $"{item.Id}.linkText");
                            Require(item.LinkUrl, $"{item.Id}.linkUrl");
                            if (!Uri.TryCreate(item.LinkUrl, UriKind.Absolute, out var uri)
                                || uri.Scheme is not ("https" or "http")) {
                                throw new InvalidDataException($"Settings maskedInput {item.Id} 的 linkUrl 无效。");
                            }
                        }
                        break;
                }
                if (item.Type != SettingsItemKind.About && item.Icon is null) {
                    throw new InvalidDataException($"Settings Definition 缺少 {item.Id}.icon。");
                }
                if (item.Type != SettingsItemKind.Toggle && item.SettingKey is not null
                    || item.Type != SettingsItemKind.Choice && item.ChoiceKey is not null
                    || item.Type != SettingsItemKind.Action
                        && (item.ActionId is not null || item.ButtonText is not null)
                    || item.Type is not (SettingsItemKind.Info or SettingsItemKind.About) && item.ValueKey is not null
                    || item.Type != SettingsItemKind.MaskedInput
                        && (item.InputKey is not null || item.Placeholder is not null
                            || item.LinkText is not null || item.LinkUrl is not null)) {
                    throw new InvalidDataException($"Settings item {item.Id} 包含不属于 {item.Type} 的绑定字段。");
                }
            }
            if (section.Items.FirstOrDefault()?.JoinPrevious == true) {
                throw new InvalidDataException($"Settings section {section.Id} 的首项没有可合并的卡片。");
            }
        }
        return definition;

        void RequireId(string id)
        {
            Require(id, "id");
            if (!ids.Add(id)) {
                throw new InvalidDataException($"Settings Definition 存在重复 id：{id}。");
            }
        }
    }

    private static void Require(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value)) {
            throw new InvalidDataException($"Settings Definition 缺少 {field}。");
        }
    }
}

internal sealed record SettingsSectionDefinition
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required SymbolRegular Icon { get; init; }
    public string? Description { get; init; }
    public required SettingsItemDefinition[] Items { get; init; }
}

internal sealed record SettingsItemDefinition
{
    public required string Id { get; init; }
    public required SettingsItemKind Type { get; init; }
    public SymbolRegular? Icon { get; init; }
    public bool JoinPrevious { get; init; }
    public string? Title { get; init; }
    public string? Description { get; init; }
    public string? SettingKey { get; init; }
    public string? ChoiceKey { get; init; }
    public string? ActionId { get; init; }
    public string? ButtonText { get; init; }
    public string? ValueKey { get; init; }
    public string? InputKey { get; init; }
    public string? Placeholder { get; init; }
    public string? LinkText { get; init; }
    public string? LinkUrl { get; init; }
}
