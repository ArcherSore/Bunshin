namespace ProjectModel;

public sealed partial class ProjectPlanModule
{
    public IReadOnlyList<ConfigurationGroup> ConfigurationGroups => _config.ConfigurationGroups;

    public Guid CreateConfigurationGroup(Guid? withConfiguration = null)
    {
        var group = new ConfigurationGroup {
            Id = Guid.NewGuid(), Name = "新建组",
            MemberIds = withConfiguration is { } member ? [member] : []
        };
        var groups = withConfiguration is { } id ? WithoutGroupMember(id) : ConfigurationGroups;
        SaveConfig(_config with { ConfigurationGroups = [.. groups, group] });
        return group.Id;
    }

    public void RenameConfigurationGroup(Guid id, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) {
            throw new InvalidDataException("配置组名称不能为空。");
        }
        var group = FindConfigurationGroup(id);
        name = name.Trim();
        if (group.Name != name) {
            SaveConfig(_config with {
                ConfigurationGroups = ConfigurationGroups.Select(g => g.Id == id ? group with { Name = name } : g).ToArray()
            });
        }
    }

    public void DeleteConfigurationGroup(Guid id)
    {
        var group = FindConfigurationGroup(id);
        SaveConfig(_config with { ConfigurationGroups = ConfigurationGroups.Where(g => g != group).ToArray() });
    }

    // The position counts members of the target group after the configuration has left its old place; none appends.
    public void MoveConfigurationToGroup(Guid configurationId, Guid? groupId, int? position = null)
    {
        var groups = WithoutGroupMember(configurationId);
        if (groupId is { } target) {
            var index = groups.FindIndex(g => g.Id == target);
            var members = groups[index].MemberIds.ToList();
            members.Insert(position ?? members.Count, configurationId);
            groups[index] = groups[index] with { MemberIds = members };
        }
        SaveConfig(_config with { ConfigurationGroups = groups });
    }

    public void SetParticipatesInGroupRun(Guid configurationId, bool participates)
    {
        var configuration = FindConfiguration(configurationId);
        if (configuration.ParticipatesInGroupRun != participates) {
            SaveConfiguration(configuration with { ParticipatesInGroupRun = participates });
        }
    }

    public void MoveConfigurationGroup(Guid id, int position)
    {
        var groups = ConfigurationGroups.ToList();
        var group = FindConfigurationGroup(id);
        groups.Remove(group);
        groups.Insert(position, group);
        SaveConfig(_config with { ConfigurationGroups = groups });
    }

    private List<ConfigurationGroup> WithoutGroupMember(Guid configurationId) =>
        ConfigurationGroups.Select(g => g.MemberIds.Contains(configurationId)
            ? g with { MemberIds = g.MemberIds.Where(id => id != configurationId).ToArray() } : g).ToList();

    private ConfigurationGroup FindConfigurationGroup(Guid id) =>
        ConfigurationGroups.SingleOrDefault(group => group.Id == id)
        ?? throw new InvalidOperationException("目标配置组已不存在。");
}
