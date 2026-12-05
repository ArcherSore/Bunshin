namespace ProjectModel;

public sealed record SchedulePolicy
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required bool Enabled { get; init; }
    public required IReadOnlyList<DayOfWeek> Days
    {
        get;
        init => field = value.Distinct().Order().ToList().AsReadOnly();
    }
    public required IReadOnlyList<TimeOnly> Times
    {
        get;
        init => field = value.Select(time => new TimeOnly(time.Hour, time.Minute)).Distinct().Order()
            .ToList().AsReadOnly();
    }

    public bool FiresAt(DayOfWeek day, TimeOnly time) => Enabled && Days.Contains(day) && Times.Contains(time);
}

// The owner of a schedule policy list is a configuration or a configuration group; their ids never collide.
public sealed partial class ProjectPlanModule
{
    public IReadOnlyList<SchedulePolicy> GetSchedulePolicies(Guid ownerId) =>
        ConfigurationGroups.SingleOrDefault(group => group.Id == ownerId)?.SchedulePolicies
        ?? FindConfiguration(ownerId).SchedulePolicies;

    public SchedulePolicy AddSchedulePolicy(Guid ownerId, string name)
    {
        var policy = new SchedulePolicy {
            Id = Guid.NewGuid(), Name = name, Enabled = true, Times = [new TimeOnly(8, 0)],
            Days = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday]
        };
        SaveSchedulePolicies(ownerId, [.. GetSchedulePolicies(ownerId), policy]);
        return policy;
    }

    public void UpdateSchedulePolicy(Guid ownerId, SchedulePolicy policy)
    {
        var policies = GetSchedulePolicies(ownerId).ToList();
        var index = policies.FindIndex(item => item.Id == policy.Id);
        if (index < 0) {
            throw new InvalidDataException("该配置或组中没有此定时策略。");
        }
        policies[index] = policy;
        SaveSchedulePolicies(ownerId, policies);
    }

    public bool DeleteSchedulePolicy(Guid ownerId, Guid policyId)
    {
        var existing = GetSchedulePolicies(ownerId);
        var policies = existing.Where(item => item.Id != policyId).ToArray();
        if (policies.Length == existing.Count) {
            return false;
        }
        SaveSchedulePolicies(ownerId, policies);
        return true;
    }

    private void SaveSchedulePolicies(Guid ownerId, IReadOnlyList<SchedulePolicy> policies)
    {
        if (ConfigurationGroups.Any(group => group.Id == ownerId)) {
            SaveConfig(_config with {
                ConfigurationGroups = ConfigurationGroups.Select(group =>
                    group.Id == ownerId ? group with { SchedulePolicies = policies } : group).ToArray()
            });
        } else {
            SaveConfiguration(FindConfiguration(ownerId) with { SchedulePolicies = policies });
        }
    }
}
