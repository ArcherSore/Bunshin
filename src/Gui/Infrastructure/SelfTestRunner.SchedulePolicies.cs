using ProjectModel;

namespace Gui.Infrastructure;

internal static partial class SelfTestRunner
{
    private static void VerifySchedulePolicies(string testDirectory, string projectDirectory)
    {
        var path = Path.Combine(testDirectory, "schedule-policies.json");
        var a = Guid.NewGuid();
        File.WriteAllText(path, $$"""
            {"SchemaVersion":3,"ActiveConfigurationId":"{{a}}","Configurations":[{"Id":"{{a}}","Name":"A"}]}
            """);
        var project = ProjectPlanModule.Open(projectDirectory, path);
        if (project.ActiveConfigurationId != a || project.GetSchedulePolicies(a).Count != 0) {
            throw new InvalidOperationException("旧配置应保留身份，并从空策略列表开始。");
        }
        var b = project.CreateConfiguration();
        var added = project.AddSchedulePolicy(a, "早间");
        project.RenameConfiguration(a, "日常");
        var reopened = ProjectPlanModule.Open(projectDirectory, path);
        var policy = reopened.GetSchedulePolicies(a).Single();
        DayOfWeek[] workdays = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday,
            DayOfWeek.Thursday, DayOfWeek.Friday];
        if (reopened.ActiveConfigurationId != b || reopened.GetSchedulePolicies(b).Count != 0
            || policy.Id != added.Id || policy.Name != "早间" || !policy.Enabled
            || !policy.Days.ToHashSet().SetEquals(workdays) || !policy.Times.SequenceEqual([new TimeOnly(8, 0)])) {
            throw new InvalidOperationException("默认策略应在工作日 08:00 启用，并在重命名和重开后仍归原配置。");
        }
        var weekend = reopened.AddSchedulePolicy(a, "周末");
        var morning = new TimeOnly(8, 0);
        var night = new TimeOnly(20, 0);
        reopened.UpdateSchedulePolicy(a, policy with { Name = "工作日早晚", Enabled = false,
            Times = [night, morning, new TimeOnly(8, 0, 30)] });
        reopened.UpdateSchedulePolicy(a, weekend with { Days = [DayOfWeek.Saturday, DayOfWeek.Sunday] });
        reopened = ProjectPlanModule.Open(projectDirectory, path);
        policy = reopened.GetSchedulePolicies(a).Single(item => item.Id == added.Id);
        var savedWeekend = reopened.GetSchedulePolicies(a).Single(item => item.Id == weekend.Id);
        if (policy.Enabled || policy.Name != "工作日早晚" || !policy.Days.ToHashSet().SetEquals(workdays)
            || !policy.Times.SequenceEqual([morning, night])
            || !savedWeekend.Days.ToHashSet().SetEquals([DayOfWeek.Saturday, DayOfWeek.Sunday])) {
            throw new InvalidOperationException("修改后应分别保留各策略的名称、开关和星期，并按分钟排序去重。");
        }
        reopened.DeleteSchedulePolicy(a, weekend.Id);
        reopened.UpdateSchedulePolicy(a, policy with { Enabled = true });
        reopened = ProjectPlanModule.Open(projectDirectory, path);
        var remaining = reopened.GetSchedulePolicies(a).Single();
        if (!remaining.Enabled || remaining.Id != added.Id || reopened.GetSchedulePolicies(b).Count != 0) {
            throw new InvalidOperationException("删除策略和重新启用另一条策略后，应只留下配置 A 的工作日策略。");
        }
    }

    // A group owns its policies through the same calls as a configuration, and they go with the group.
    private static void VerifyConfigurationGroupSchedulePolicies(string testDirectory, string projectDirectory)
    {
        var path = Path.Combine(testDirectory, "group-schedule-policies.json");
        var project = ProjectPlanModule.Open(projectDirectory, path);
        var member = project.ActiveConfigurationId;
        var group = project.CreateConfigurationGroup(member);
        var morning = project.AddSchedulePolicy(group, "早班");
        var weekend = project.AddSchedulePolicy(group, "周末");
        project.UpdateSchedulePolicy(group, weekend with { Days = [DayOfWeek.Saturday], Times = [new TimeOnly(9, 30)] });
        var reopened = ProjectPlanModule.Open(projectDirectory, path);
        var policies = reopened.GetSchedulePolicies(group);
        if (policies.Count != 2 || policies[0].Id != morning.Id || policies[1].Days.Single() != DayOfWeek.Saturday
            || policies[1].Times.Single() != new TimeOnly(9, 30) || reopened.GetSchedulePolicies(member).Count != 0
            || reopened.ConfigurationGroups.Single().SchedulePolicies.Count != 2) {
            throw new InvalidOperationException("组的定时应与配置共用增改接口，重开后仍归组所有，不影响成员。");
        }
        if (!reopened.DeleteSchedulePolicy(group, morning.Id) || reopened.GetSchedulePolicies(group).Single().Id != weekend.Id
            || reopened.DeleteSchedulePolicy(group, morning.Id)) {
            throw new InvalidOperationException("删除组的定时应只移除那一条。");
        }
        reopened.DeleteConfigurationGroup(group);
        reopened = ProjectPlanModule.Open(projectDirectory, path);
        if (reopened.ConfigurationGroups.Count != 0 || reopened.GetSchedulePolicies(member).Count != 0) {
            throw new InvalidOperationException("删除组应一并删除组的定时，成员的定时不变。");
        }
    }

    private static void VerifyInvalidSchedulePolicies(string testDirectory, string projectDirectory)
    {
        var path = Path.Combine(testDirectory, "invalid-schedule-policies.json");
        var id = Guid.NewGuid();
        var policy = $$"""
            {"Id":"{{Guid.NewGuid()}}","Name":"早班","Enabled":true,"Days":[1],"Times":["08:00:00"]}
            """;
        var invalidDay = policy.Replace("[1]", "[7]");
        foreach (var invalid in new[] { "null", "[null]", $"[{policy},{policy}]", $"[{invalidDay}]" }) {
            var json = $$"""
                {"SchemaVersion":3,"ActiveConfigurationId":"{{id}}","Configurations":[
                    {"Id":"{{id}}","Name":"原配置","SchedulePolicies":{{invalid}}}]}
                """;
            File.WriteAllText(path, json);
            var project = ProjectPlanModule.Open(projectDirectory, path);
            if (!project.ConfigurationsUnreadable || File.ReadAllText(path) != json) {
                throw new InvalidOperationException("损坏的定时策略必须触发配置读取警告，并保留原文件。");
            }
        }
    }
}
