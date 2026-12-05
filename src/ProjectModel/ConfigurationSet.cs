using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ProjectModel;

public sealed record ConfigurationSet
{
    public const int CurrentSchemaVersion = 5;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public Guid ActiveConfigurationId { get; init; }
    public required IReadOnlyList<TaskConfiguration> Configurations { get; init; }
    public IReadOnlyList<ConfigurationGroup> ConfigurationGroups { get; init; } = [];
}

public sealed record ConfigurationGroup
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public IReadOnlyList<Guid> MemberIds { get; init; } = [];
    public IReadOnlyList<SchedulePolicy> SchedulePolicies { get; init; } = [];

    // The members a run of the whole group goes through, in group order.
    public IEnumerable<Guid> RunMembers(IEnumerable<TaskConfiguration> configurations) =>
        MemberIds.Where(id => configurations.Any(c => c.Id == id && c.ParticipatesInGroupRun));
}

public sealed record TaskKey(Protocol.PlanItemKind Kind, string Name);

public sealed record TaskConfiguration
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public IReadOnlyList<string> SelectedTasks { get; init; } = [];
    public IReadOnlyList<string> SelectedPretasks { get; init; } = [];
    public IReadOnlyList<TaskKey> DisabledItems { get; init; } = [];
    public bool ParticipatesInGroupRun { get; init; } = true;
    public IReadOnlyList<SchedulePolicy> SchedulePolicies
    {
        get;
        init => field = value.ToList().AsReadOnly();
    } = [];
    public IReadOnlyDictionary<string, JsonElement> ExplicitOptions { get; init; } =
        new Dictionary<string, JsonElement>(StringComparer.Ordinal);

    public IReadOnlyList<string> SelectedNames(Protocol.PlanItemKind kind) =>
        kind == Protocol.PlanItemKind.Pretask ? SelectedPretasks : SelectedTasks;
}

internal sealed class ConfigurationSetStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() {
        PropertyNamingPolicy = null,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly string _path;
    private readonly Action<string>? _log;
    private bool _protectOriginal;
    private bool _originalBackedUp;
    internal string? LoadWarning { get; private set; }
    internal bool Unreadable => _protectOriginal;
    internal bool WasMissing { get; private set; }

    internal ConfigurationSetStore(string path, Action<string>? log = null)
    {
        _path = Path.GetFullPath(path);
        _log = log;
    }

    internal ConfigurationSet Load()
    {
        ConfigurationSet config;
        var changes = new List<string>();
        try {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("SchemaVersion", out var version)
                || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var schema)) {
                throw new InvalidDataException("任务配置缺少合法的 SchemaVersion。");
            }
            if (schema != ConfigurationSet.CurrentSchemaVersion) {
                changes.Add($"SchemaVersion {schema} -> {ConfigurationSet.CurrentSchemaVersion}");
            }
            if (schema == 1) {
                var legacy = root.Deserialize<LegacyConfig>(JsonOptions)
                    ?? throw new InvalidDataException("任务配置为空。");
                var migrated = new TaskConfiguration {
                    Id = Guid.NewGuid(), Name = "配置 1",
                    SelectedTasks = legacy.SelectedTasks, ExplicitOptions = legacy.ExplicitOptions
                };
                config = new ConfigurationSet { ActiveConfigurationId = migrated.Id, Configurations = [migrated] };
            } else if (schema is 2 or 3 or 4 || schema == ConfigurationSet.CurrentSchemaVersion) {
                var active = root.TryGetProperty("ActiveConfigurationId", out var pointer)
                    && pointer.ValueKind == JsonValueKind.String && pointer.TryGetGuid(out var id) ? id : Guid.Empty;
                var node = JsonNode.Parse(root.GetRawText())!;
                node["ActiveConfigurationId"] = active;
                node["SchemaVersion"] = ConfigurationSet.CurrentSchemaVersion;
                config = node.Deserialize<ConfigurationSet>(JsonOptions)
                    ?? throw new InvalidDataException("任务配置为空。");
                Validate(config, requireActive: false);
                if (config.Configurations.Count == 0) {
                    config = CreateEmpty() with { ConfigurationGroups = config.ConfigurationGroups };
                    changes.Add("配置列表为空");
                } else if (!config.Configurations.Any(item => item.Id == active)) {
                    config = config with { ActiveConfigurationId = config.Configurations[0].Id };
                    changes.Add("激活配置不存在");
                }
            } else {
                throw new InvalidDataException($"不支持 任务配置SchemaVersion {schema}。");
            }
            Validate(config);
        } catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) {
            WasMissing = true;
            _log?.Invoke("任务配置文件不存在，使用默认配置。");
            return CreateEmpty();
        } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or JsonException or InvalidDataException or ArgumentException) {
            _protectOriginal = true;
            LoadWarning = $"无法读取任务配置，已提供空配置。首次保存前将保留原文件。{exception.Message}";
            return CreateEmpty();
        }
        if (changes.Count != 0) {
            try {
                Save(config);
                _log?.Invoke($"已更新任务配置文件 [reason={string.Join("；", changes)}]");
            } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
                LoadWarning = $"配置已加载，但未能保存迁移或激活位置，原文件保持不变。{exception.Message}";
            }
        }
        return config;
    }

    private static ConfigurationSet CreateEmpty()
    {
        var empty = new TaskConfiguration { Id = Guid.NewGuid(), Name = "配置 1" };
        return new ConfigurationSet { ActiveConfigurationId = empty.Id, Configurations = [empty] };
    }

    internal void Save(ConfigurationSet config)
    {
        Validate(config);
        if (_protectOriginal && !_originalBackedUp) {
            var backup = Path.Combine(Path.GetDirectoryName(_path)!,
                $"{Path.GetFileNameWithoutExtension(_path)}.invalid-{DateTime.UtcNow:yyyyMMddHHmmssfffffff}.json");
            File.Copy(_path, backup, overwrite: false);
            _originalBackedUp = true;
            _log?.Invoke($"已备份无法读取的任务配置 [backup={Path.GetFileName(backup)}]");
        }

        var directory = Path.GetDirectoryName(_path)
                        ?? throw new InvalidOperationException("任务配置路径没有父目录。 ");
        Directory.CreateDirectory(directory);
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
        try {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                JsonSerializer.Serialize(stream, config, JsonOptions);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, _path, overwrite: true);
            _protectOriginal = false;
            LoadWarning = null;
        } finally {
            if (File.Exists(tempPath)) {
                File.Delete(tempPath);
            }
        }
    }

    private sealed record LegacyConfig
    {
        public int SchemaVersion { get; init; }
        public IReadOnlyList<string> SelectedTasks { get; init; } = [];
        public IReadOnlyDictionary<string, JsonElement> ExplicitOptions { get; init; } =
            new Dictionary<string, JsonElement>(StringComparer.Ordinal);
    }

    private static void Validate(ConfigurationSet config, bool requireActive = true)
    {
        if (config.SchemaVersion != ConfigurationSet.CurrentSchemaVersion || config.Configurations is null
            || config.ConfigurationGroups is null) {
            throw new InvalidDataException("任务配置必须包含有效的 V5 配置和配置组列表。");
        }
        var ids = new HashSet<Guid>();
        foreach (var item in config.Configurations) {
            if (item is null || item.Id == Guid.Empty || !ids.Add(item.Id) || string.IsNullOrWhiteSpace(item.Name)) {
                throw new InvalidDataException("配置 Id 必须非空且唯一，名称不能为空。");
            }
            if (!IsNameList(item.SelectedTasks) || item.ExplicitOptions is null) {
                throw new InvalidDataException("SelectedTasks 必须为不重复的 task name 列表。");
            }
            if (!IsNameList(item.SelectedPretasks)) {
                throw new InvalidDataException("SelectedPretasks 必须为不重复的 pretask name 列表。");
            }
            if (item.DisabledItems is null || item.DisabledItems.Distinct().Count() != item.DisabledItems.Count
                || item.DisabledItems.Any(key => key is null || !Enum.IsDefined(key.Kind)
                    || !item.SelectedNames(key.Kind).Contains(key.Name))) {
                throw new InvalidDataException("未勾选的任务必须属于配置且不能重复。");
            }
            ValidateSchedulePolicies(item.SchedulePolicies);
            foreach (var (name, value) in item.ExplicitOptions) {
                if (string.IsNullOrWhiteSpace(name) || value.ValueKind != JsonValueKind.Object) {
                    throw new InvalidDataException("ExplicitOptions key 必须非空，value 必须为 object。");
                }
            }
        }
        if (requireActive && !ids.Contains(config.ActiveConfigurationId)) {
            throw new InvalidDataException("ActiveConfigurationId 不存在。");
        }
        var availableMembers = new HashSet<Guid>(ids);
        foreach (var group in config.ConfigurationGroups) {
            if (group is null || group.Id == Guid.Empty || !ids.Add(group.Id) || string.IsNullOrWhiteSpace(group.Name)) {
                throw new InvalidDataException("配置组 Id 必须非空且唯一，名称不能为空。");
            }
            if (group.MemberIds is null || group.MemberIds.Any(id => !availableMembers.Remove(id))) {
                throw new InvalidDataException("配置组成员必须是存在的配置，每份配置只能加入一次。");
            }
            ValidateSchedulePolicies(group.SchedulePolicies);
        }
    }

    private static void ValidateSchedulePolicies(IReadOnlyList<SchedulePolicy> policies)
    {
        if (policies is null) {
            throw new InvalidDataException("定时策略列表不能为空。");
        }
        var policyIds = new HashSet<Guid>();
        foreach (var policy in policies) {
            if (policy is null || policy.Id == Guid.Empty || !policyIds.Add(policy.Id)
                || string.IsNullOrWhiteSpace(policy.Name) || policy.Days.Any(day => !Enum.IsDefined(day))) {
                throw new InvalidDataException("定时策略必须有有效且唯一的 Id、非空名称和有效星期。");
            }
        }
    }

    private static bool IsNameList(IReadOnlyList<string>? names) => names is not null
        && !names.Any(string.IsNullOrWhiteSpace) && names.Count == names.Distinct(StringComparer.Ordinal).Count();
}
