using ProjectModel;
using Protocol;

namespace Gui.Infrastructure;

// What the release gate needs to know about this process. Force is BUNSHIN_TELEMETRY_FORCE=1, for manual checks.
internal sealed record TelemetryBuild(string GuiVersion, bool DebugBuild, bool SelfTest, bool Force)
{
    internal static bool SelfTestProcess { get; set; }

    internal static TelemetryBuild Current => new(App.ApplicationVersion,
#if DEBUG
        DebugBuild: true,
#else
        DebugBuild: false,
#endif
        SelfTestProcess, Environment.GetEnvironmentVariable("BUNSHIN_TELEMETRY_FORCE") == "1");
}

// The only place deciding whether telemetry may run (ADR 0009): a released GUI and a released project, never in a
// self-test. Force lifts the development-version checks alone; the user's choice still travels as Enabled.
internal static class TelemetryGate
{
    internal static bool IsAvailable(TelemetryBuild build, ProjectTelemetry? telemetry, string projectVersion) =>
        telemetry is not null && !build.SelfTest
        && (build.Force || !build.DebugBuild && !ReleaseVersion.IsDebug(build.GuiVersion, emptyIsDevelopment: true)
            && !ReleaseVersion.IsDebug(projectVersion, emptyIsDevelopment: false));

    internal static TelemetryOptions? CreateOptions(TelemetryBuild build, ProjectTelemetry? telemetry,
        string projectName, string projectVersion, bool enabled) =>
        telemetry is not null && IsAvailable(build, telemetry, projectVersion)
            ? new TelemetryOptions(telemetry.Dsn, $"{AppIdentity.Name}@{build.GuiVersion.Split('+')[0]}+{projectName}@"
                + projectVersion, telemetry.Environment ?? "production", telemetry.Tracing, telemetry.TracesSampleRate,
                telemetry.FailureAttachmentsSampleRate) { Enabled = enabled }
            : null;
}
