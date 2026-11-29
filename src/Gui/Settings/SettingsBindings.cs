using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Media;
using ProjectModel;

namespace Gui.Settings;

internal abstract class SettingsObservable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (!EqualityComparer<T>.Default.Equals(field, value)) {
            field = value;
            Raise(property!);
        }
    }

    protected void Raise(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

internal sealed class SettingsToggle(Action<bool> save) : SettingsObservable
{
    private bool _value = true;
    private bool _isEnabled = true;
    private bool _isVisible = true;
    private string _status = "";

    public string Status { get => _status; set => Set(ref _status, value); }
    public bool IsEnabled { get => _isEnabled; set => Set(ref _isEnabled, value); }
    public bool IsVisible { get => _isVisible; set => Set(ref _isVisible, value); }

    public bool Value
    {
        get => _value;
        set {
            if (_value == value) { return; }
            Set(ref _value, value);
            save(value);
        }
    }

    // Reading a preference must never write it back during startup or rendering.
    internal void Initialize(bool value) => Set(ref _value, value, nameof(Value));
}

internal sealed record SettingsChoiceOption(string? Id, string Name);

// Picks one of a list that changes while the application runs. The first option is always "none", which has no Id.
internal sealed class SettingsChoice(string noneName, Action<string?> save) : SettingsObservable
{
    private IReadOnlyList<SettingsChoiceOption> _options = [new(null, noneName)];
    private SettingsChoiceOption? _selected;
    private bool _isEnabled = true;
    private bool _isVisible = true;
    private string _status = "";

    public IReadOnlyList<SettingsChoiceOption> Options => _options;
    public bool IsEnabled { get => _isEnabled; set => Set(ref _isEnabled, value); }
    public bool IsVisible { get => _isVisible; set => Set(ref _isVisible, value); }
    public string Status { get => _status; set => Set(ref _status, value); }

    public SettingsChoiceOption Selected
    {
        get => _selected ?? _options[0];
        set {
            // A ComboBox clears its selection while the options are swapped; that is not a choice.
            if (value is null || value == Selected) { return; }
            if (!IsEnabled) {
                Raise(nameof(Selected));
                return;
            }
            var previous = Selected;
            _selected = value;
            try {
                save(value.Id);
                Status = "";
            } catch (Exception) {
                _selected = previous;
                Status = "无法保存设置，已恢复原选择，请重试。";
            }
            Raise(nameof(Selected));
        }
    }

    // Reading the list must never write the choice back; a choice that is no longer listed falls back to none.
    // An unchanged list keeps the bound ComboBox as it is.
    internal void SetOptions(IEnumerable<SettingsChoiceOption> options, string? selectedId)
    {
        IReadOnlyList<SettingsChoiceOption> next = [_options[0], .. options];
        var selected = next.FirstOrDefault(option => option.Id == selectedId) ?? next[0];
        if (next.SequenceEqual(_options) && selected == Selected) {
            return;
        }
        _options = next;
        _selected = selected;
        Raise(nameof(Options));
        Raise(nameof(Selected));
    }
}

internal sealed class SettingsAction(Func<Task> execute) : SettingsObservable, ICommand
{
    private bool _isEnabled = true;
    private bool _isVisible = true;
    private string _status = "";
    private string? _toolTip;

    public bool IsVisible { get => _isVisible; set => Set(ref _isVisible, value); }

    public bool IsEnabled
    {
        get => _isEnabled;
        set {
            if (_isEnabled == value) { return; }
            Set(ref _isEnabled, value);
            CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public string Status { get => _status; set => Set(ref _status, value); }
    public string? ToolTip { get => _toolTip; set => Set(ref _toolTip, value); }
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => IsEnabled;
    public async void Execute(object? parameter) => await ExecuteAsync();
    internal Task ExecuteAsync() => IsEnabled ? execute() : Task.CompletedTask;
}

internal enum SettingsValueTone { Muted, Success, Warning, Error }

internal sealed class SettingsValue : SettingsObservable
{
    private string _text = "";
    private string _status = "";
    private bool _isVisible = true;
    private SettingsValueTone _tone = SettingsValueTone.Muted;

    public string Text { get => _text; set => Set(ref _text, value); }
    public string Status { get => _status; set => Set(ref _status, value); }
    public bool IsVisible { get => _isVisible; set => Set(ref _isVisible, value); }
    public SettingsValueTone Tone { get => _tone; set => Set(ref _tone, value); }
}

internal sealed class SettingsMaskedInput(
    Action<string> persist, Action<Uri> openLink, Action<string>? committed = null) : SettingsObservable
{
    private string _value = "";
    private bool _isEnabled = true;
    private bool _isVisible = true;
    private string _status = "";
    private string _noteLinkText = "";
    private string _noteAfterLink = "";

    public string Value => _value;
    public bool IsEnabled { get => _isEnabled; set => Set(ref _isEnabled, value); }
    public bool IsVisible { get => _isVisible; set => Set(ref _isVisible, value); }
    public string Status { get => _status; set => Set(ref _status, value); }
    public string NoteLinkText => _noteLinkText;
    public string NoteAfterLink => _noteAfterLink;
    public string Note => $"{_noteLinkText}{_noteAfterLink}";

    internal void Initialize(string value) => Set(ref _value, value, nameof(Value));

    internal void SetExplanation(string linkText, string afterLink)
    {
        if (_noteLinkText == linkText && _noteAfterLink == afterLink) {
            return;
        }
        _noteLinkText = linkText;
        _noteAfterLink = afterLink;
        Raise(nameof(NoteLinkText));
        Raise(nameof(NoteAfterLink));
        Raise(nameof(Note));
    }

    internal bool Commit(string? rawValue)
    {
        var next = rawValue?.Trim() ?? "";
        if (!IsEnabled) {
            Raise(nameof(Value));
            return false;
        }
        // Enter followed by blur submits the same value twice; skip unchanged values.
        if (string.Equals(next, _value, StringComparison.Ordinal)) {
            return false;
        }
        var previous = _value;
        try {
            persist(next);
            _value = next;
            Status = "";
            Raise(nameof(Value));
        } catch (Exception) {
            _value = previous;
            Status = "无法保存设置，已恢复原值，请重试。";
            Raise(nameof(Value));
            return false;
        }
        committed?.Invoke(next);
        return true;
    }

    internal void OpenLink(string? url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http") {
            openLink(uri);
        }
    }
}

internal sealed class ProjectAboutSettings : SettingsObservable
{
    private ProjectAbout? _content;
    private ImageSource? _icon;
    private Action<Uri> _openLink = _ => { };
    public ProjectAbout? Content { get => _content; set => Set(ref _content, value); }
    // Null shows the application's own icon.
    public ImageSource? Icon { get => _icon; set => Set(ref _icon, value); }
    public Action<Uri> OpenLink { get => _openLink; set => Set(ref _openLink, value); }
}

internal sealed class SettingsRegistry
{
    internal ProjectAboutSettings About { get; } = new();
    internal Dictionary<string, SettingsToggle> Toggles { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, SettingsChoice> Choices { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, SettingsAction> Actions { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, SettingsValue> Values { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, SettingsMaskedInput> MaskedInputs { get; } = new(StringComparer.Ordinal);

    internal SettingsPageModel Bind(SettingsDefinition definition)
    {
        return new SettingsPageModel(definition, definition.Sections.Select(section =>
            new SettingsSectionModel(section, section.Items.Select(BindItem).ToArray())).ToArray());
    }

    private SettingsItemModel BindItem(SettingsItemDefinition item) => item.Type switch {
        SettingsItemKind.Toggle => new(item, Toggle: Resolve(Toggles, item.SettingKey!, item.Id)),
        SettingsItemKind.Choice => new(item, Choice: Resolve(Choices, item.ChoiceKey!, item.Id)),
        SettingsItemKind.Action => new(item, Action: Resolve(Actions, item.ActionId!, item.Id)),
        SettingsItemKind.Info => new(item,
            Value: item.ValueKey is null ? null : Resolve(Values, item.ValueKey, item.Id)),
        SettingsItemKind.About => new(item, About: About,
            Value: item.ValueKey is null ? null : Resolve(Values, item.ValueKey, item.Id)),
        SettingsItemKind.MaskedInput => new(item, MaskedInput: Resolve(MaskedInputs, item.InputKey!, item.Id)),
        _ => throw new InvalidDataException($"未知 Settings item type：{item.Type}。")
    };

    private static T Resolve<T>(Dictionary<string, T> registrations, string key, string itemId)
        => registrations.TryGetValue(key, out var binding) ? binding
            : throw new InvalidDataException($"Settings item {itemId} 引用了未注册的 key：{key}。");
}

internal sealed record SettingsPageModel(SettingsDefinition Definition, IReadOnlyList<SettingsSectionModel> Sections);
internal sealed record SettingsSectionModel(
    SettingsSectionDefinition Definition, IReadOnlyList<SettingsItemModel> Items)
{
    public IReadOnlyList<IReadOnlyList<SettingsItemModel>> Cards { get; } = GroupCards(Items);

    private static List<List<SettingsItemModel>> GroupCards(IReadOnlyList<SettingsItemModel> items)
    {
        var cards = new List<List<SettingsItemModel>>();
        foreach (var item in items) {
            if (!item.Definition.JoinPrevious) { cards.Add([]); }
            cards[^1].Add(item);
        }
        return cards;
    }
}

internal sealed record SettingsItemModel(SettingsItemDefinition Definition,
    SettingsToggle? Toggle = null, SettingsAction? Action = null, SettingsValue? Value = null,
    ProjectAboutSettings? About = null, SettingsChoice? Choice = null, SettingsMaskedInput? MaskedInput = null);
