using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Updates;

public enum UpdateChannel { Stable, Beta }
public enum UpdateSource { GitHub, MirrorChyan }
public sealed record EngineUpdate(string Version, string Notes, string? Descriptor, string? ReleaseUrl = null);
public sealed record EngineCheckResult(
    string CurrentVersion, EngineUpdate? Update, UpdateSource? Source = null, string? Warning = null,
    string? Diagnostics = null, DateTimeOffset? CdkExpiresAtUtc = null, bool CdkExpired = false);
// Phase "source" names the download source, the version being downloaded and why an earlier source was left.
public sealed record EngineProgress(string Phase, long Bytes, long Total, double BytesPerSecond,
    UpdateSource? Source = null, string? Version = null, string? Notes = null, string? Reason = null);
// A null Reference means the source reported nothing newer than the installed version.
public sealed record EnginePrepareResult(string? Reference, string? Version = null, string? Notes = null,
    UpdateSource? Source = null, string? Reason = null)
{
    public bool UpToDate => Reference is null;
}

public sealed partial class UpdateEngineClient(ProcessStartInfo start, TimeSpan? timeout = null)
{
    // The Engine's file name in the package; UpdateEngine/Cargo.toml and the package scripts must agree.
    public const string FileName = "update-engine.exe";
    public const int MaxMessageBytes = 1024 * 1024;
    public const string DiagnosticsKey = "UpdateEngineDiagnostics";
    // Covers Engine's shared 60s check budget (MirrorChyan primary/backup + GitHub fallback) plus process exit margin.
    public static readonly TimeSpan DefaultCheckTimeout = TimeSpan.FromSeconds(75);
    private const int MaxStderrChars = 4096;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions RequestJsonOptions = new() {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [GeneratedRegex(@"https?://[^\s""'<>]+?\?[^\s""'<>]+|[^\s""'<>/?]+\?[^\s""'<>]*=[^\s""'<>]*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QueryUrlPattern();

    // What the Engine left behind when an operation failed, for the log only: Message stays what the user is shown.
    public static string? Diagnostics(Exception exception) => exception.Data[DiagnosticsKey] as string;

    // Defense-in-depth scrubbing so a CDK or signed URL can never reach GUI logs, error text or diagnostic bundles.
    public static string ScrubSensitiveText(string text, string? cdk = null)
    {
        if (string.IsNullOrEmpty(text)) {
            return text;
        }
        var scrubbed = QueryUrlPattern().Replace(text, "[redacted-url]");
        var secret = NormalizeCdk(cdk);
        if (secret is null) {
            return scrubbed;
        }
        scrubbed = scrubbed.Replace(secret, "[redacted]", StringComparison.OrdinalIgnoreCase);
        var encoded = Uri.EscapeDataString(secret);
        if (encoded.Length > 0 && !string.Equals(encoded, secret, StringComparison.OrdinalIgnoreCase)) {
            scrubbed = scrubbed.Replace(encoded, "[redacted]", StringComparison.OrdinalIgnoreCase);
        }
        return scrubbed;
    }

    public async Task<EngineCheckResult> CheckAsync(
        string installation, UpdateChannel channel, CancellationToken cancellation, string? cdk = null)
    {
        var secret = NormalizeCdk(cdk);
        var (result, stderr) = await RunAsync(new {
            protocolVersion = 1, operation = "check", installation = Path.GetFullPath(installation),
            channel = ChannelValue(channel), cdk = secret
        }, "check", null, secret, cancellation);
        var update = result.GetProperty("update");
        var warning = OptionalString(result, "warning", allowEmpty: true);
        return new EngineCheckResult(RequiredString(result, "currentVersion"), update.ValueKind == JsonValueKind.Null
            ? null : new EngineUpdate(RequiredString(update, "version"), RequiredString(update, "notes", true),
                OptionalString(update, "descriptor", allowEmpty: false),
                OptionalString(update, "releaseUrl", allowEmpty: false)),
            OptionalSource(result, "source"),
            warning is null ? null : ScrubSensitiveText(warning, secret),
            stderr,
            OptionalUnixTimestampUtc(result, "cdkExpiresAtUnixUtc"),
            OptionalBool(result, "cdkExpired"));
    }

    public async Task<EnginePrepareResult> PrepareAsync(string installation, string descriptor, UpdateChannel channel,
        IProgress<EngineProgress> progress, CancellationToken cancellation, string? cdk = null)
    {
        var secret = NormalizeCdk(cdk);
        var (result, _) = await RunAsync(new {
            protocolVersion = 1, operation = "prepare", installation = Path.GetFullPath(installation),
            descriptor, channel = ChannelValue(channel), cdk = secret
        }, "prepare", progress, secret, cancellation);
        return RequiredString(result, "status") switch {
            "upToDate" => new EnginePrepareResult(null, Source: OptionalSource(result, "source")),
            "prepared" => new EnginePrepareResult(RequiredString(result, "reference"), RequiredString(result, "version"),
                OptionalNotes(result), RequiredSource(result), Scrub(OptionalString(result, "reason", true), secret)),
            _ => throw new InvalidDataException("Update Engine 返回了不完整的消息。")
        };
    }

    private static string? Scrub(string? text, string? secret) => text is null ? null : ScrubSensitiveText(text, secret);

    private static UpdateSource RequiredSource(JsonElement root) =>
        OptionalSource(root, "source") ?? throw new InvalidDataException("Update Engine 返回了不完整的消息。");

    // Empty notes are kept: they replace earlier notes with "no notes", while a missing field keeps them.
    private static string? OptionalNotes(JsonElement root) =>
        root.TryGetProperty("notes", out var notes) && notes.ValueKind == JsonValueKind.String
            ? notes.GetString() : OptionalString(root, "notes", allowEmpty: true);

    private static string? NormalizeCdk(string? cdk)
    {
        var trimmed = cdk?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static string ChannelValue(UpdateChannel channel) => channel switch {
        UpdateChannel.Stable => "stable",
        UpdateChannel.Beta => "beta",
        _ => throw new ArgumentOutOfRangeException(nameof(channel), channel, "不支持的更新频道。")
    };

    public async Task InstallAsync(string installation, string reference, int guiPid, CancellationToken cancellation)
    {
        _ = await RunAsync(new {
            protocolVersion = 1, operation = "install", installation = Path.GetFullPath(installation), reference, guiPid
        }, "install", null, null, cancellation);
    }

    private async Task<(JsonElement Result, string? Stderr)> RunAsync(object request, string operation,
        IProgress<EngineProgress>? progress, string? secret, CancellationToken cancellation)
    {
        var trace = new EngineTrace();
        try {
            var result = await RunProcessAsync(request, operation, progress, trace, secret, cancellation);
            return (result, trace.Stderr is null ? null : ScrubSensitiveText(trace.Stderr, secret));
        } catch (Exception exception) when (exception is not OperationCanceledException) {
            exception.Data[DiagnosticsKey] = ScrubSensitiveText(trace.Describe(), secret);
            throw;
        }
    }

    private async Task<JsonElement> RunProcessAsync(object request, string operation,
        IProgress<EngineProgress>? progress, EngineTrace trace, string? secret, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var deadline = new CancellationTokenSource(timeout ?? operation switch {
            "prepare" => TimeSpan.FromSeconds(3660),
            "check" => DefaultCheckTimeout,
            _ => TimeSpan.FromSeconds(45)
        });
        using var combined = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token,
            operation == "prepare" ? CancellationToken.None : cancellation);
        var token = combined.Token;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.StandardInputEncoding = Utf8;
        start.StandardErrorEncoding = new UTF8Encoding(false);
        using var process = Process.Start(start) ?? throw new IOException("无法启动 Update Engine。");
        var stderr = DrainErrorsAsync(process.StandardError, trace, token);
        Task? cancelWrite = null;
        CancellationTokenRegistration registration = default;
        var handedOff = false;
        try {
            var input = JsonSerializer.Serialize(request, RequestJsonOptions);
            if (Utf8.GetByteCount(input) + 1 > MaxMessageBytes) {
                throw new InvalidDataException("更新命令超出大小限制。");
            }
            await process.StandardInput.WriteLineAsync(input.AsMemory(), token);
            await process.StandardInput.FlushAsync(token);
            if (operation == "prepare") {
                registration = cancellation.Register(() => {
                    deadline.CancelAfter(TimeSpan.FromSeconds(20));
                    cancelWrite = CancelPrepareAsync(process.StandardInput);
                });
            } else {
                process.StandardInput.Close();
            }
            JsonElement? result = null;
            using var stdout = new BufferedStream(process.StandardOutput.BaseStream);
            while (await ReadMessageAsync(stdout, token) is string line) {
                using var document = JsonDocument.Parse(line);
                var message = document.RootElement;
                if (message.GetProperty("protocolVersion").GetInt32() != 1 || result is not null) {
                    throw new InvalidDataException("Update Engine 返回了无效消息序列。");
                }
                var type = RequiredString(message, "type");
                if (type == "ready" && operation == "install" && RequiredString(message, "operation") == "install") {
                    handedOff = true;
                    return message.Clone();
                }
                if (type == "progress" && operation == "prepare") {
                    var phase = RequiredString(message, "phase");
                    progress?.Report(phase == "source"
                        ? new EngineProgress(phase, 0, 0, 0, RequiredSource(message), RequiredString(message, "version"),
                            OptionalNotes(message), Scrub(OptionalString(message, "reason", true), secret))
                        : new EngineProgress(phase,
                            phase == "download" ? message.GetProperty("bytes").GetInt64() : 0,
                            phase == "download" ? message.GetProperty("total").GetInt64() : 0,
                            phase == "download" ? message.GetProperty("bytesPerSecond").GetDouble() : 0));
                } else if (type is "result" or "error" or "cancelled") {
                    result = message.Clone();
                } else {
                    throw new InvalidDataException("Update Engine 返回了未知消息。");
                }
            }
            await process.WaitForExitAsync(token);
            trace.ExitCode = process.ExitCode;
            await stderr;
            cancellation.ThrowIfCancellationRequested();
            if (result is not JsonElement terminal) {
                throw new InvalidDataException("Update Engine 未返回结果。");
            }
            if (RequiredString(terminal, "type") == "error") {
                trace.Code = terminal.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
                    ? code.GetString() : null;
                throw new IOException(ScrubSensitiveText(RequiredString(terminal, "message"), secret));
            }
            if (operation == "install" || process.ExitCode != 0 || RequiredString(terminal, "type") != "result"
                || RequiredString(terminal, "operation") != operation) {
                throw new InvalidDataException("Update Engine 未正常完成操作。");
            }
            return terminal;
        } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
            throw new OperationCanceledException(cancellation);
        } catch (OperationCanceledException) {
            throw new IOException("Update Engine 操作超时，请重试。");
        } catch (Exception exception) when (exception is JsonException or KeyNotFoundException
            or InvalidOperationException or DecoderFallbackException or FormatException) {
            throw new InvalidDataException("Update Engine 返回了无效消息。", exception);
        } finally {
            await registration.DisposeAsync();
            try {
                if (!handedOff && !process.HasExited) { process.Kill(entireProcessTree: true); }
            } catch (Exception exception) when (exception is InvalidOperationException
                or System.ComponentModel.Win32Exception) { }
            deadline.Cancel();
            if (cancelWrite is not null) { await cancelWrite; }
            try { await stderr; } catch (Exception e) when (e is OperationCanceledException or IOException) { }
        }
    }

    private static async Task CancelPrepareAsync(StreamWriter input)
    {
        try {
            await input.WriteLineAsync("""{"protocolVersion":1,"operation":"cancel"}""");
            await input.FlushAsync();
        } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    private static string RequiredString(JsonElement root, string name, bool allowEmpty = false)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var property)
            || property.ValueKind != JsonValueKind.String) {
            throw new InvalidDataException("Update Engine 返回了不完整的消息。");
        }
        var value = property.GetString()!;
        return allowEmpty || value.Length > 0 ? value
            : throw new InvalidDataException("Update Engine 返回了不完整的消息。");
    }

    private static string? OptionalString(JsonElement root, string name, bool allowEmpty)
    {
        if (root.ValueKind != JsonValueKind.Object) {
            throw new InvalidDataException("Update Engine 返回了不完整的消息。");
        }
        if (!root.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null) {
            return null;
        }
        if (property.ValueKind != JsonValueKind.String) {
            throw new InvalidDataException("Update Engine 返回了不完整的消息。");
        }
        var value = property.GetString()!;
        if (allowEmpty) {
            return value.Length > 0 ? value : null;
        }
        return value.Length > 0 ? value : throw new InvalidDataException("Update Engine 返回了不完整的消息。");
    }

    private static DateTimeOffset? OptionalUnixTimestampUtc(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object) {
            throw new InvalidDataException("Update Engine 返回了不完整的消息。");
        }
        if (!root.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null) {
            return null;
        }
        if (property.ValueKind != JsonValueKind.Number || !property.TryGetInt64(out var seconds)
            || seconds <= 0 || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds()) {
            throw new InvalidDataException("Update Engine 返回了不完整的消息。");
        }
        return DateTimeOffset.FromUnixTimeSeconds(seconds);
    }

    private static bool OptionalBool(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object) {
            throw new InvalidDataException("Update Engine 返回了不完整的消息。");
        }
        if (!root.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null) {
            return false;
        }
        if (property.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) {
            throw new InvalidDataException("Update Engine 返回了不完整的消息。");
        }
        return property.GetBoolean();
    }

    private static UpdateSource? OptionalSource(JsonElement root, string name)
    {
        if (OptionalString(root, name, allowEmpty: false) is not string value) {
            return null;
        }
        return value switch {
            "github" => UpdateSource.GitHub,
            "mirrorchyan" => UpdateSource.MirrorChyan,
            _ => throw new InvalidDataException("Update Engine 返回了不完整的消息。")
        };
    }

    private static async Task<string?> ReadMessageAsync(Stream stream, CancellationToken cancellation)
    {
        using var output = new MemoryStream();
        var buffer = new byte[1];
        while (await stream.ReadAsync(buffer, cancellation) > 0) {
            output.WriteByte(buffer[0]);
            if (output.Length > MaxMessageBytes) { throw new InvalidDataException("Update Engine 消息过大。"); }
            if (buffer[0] == '\n') { return Utf8.GetString(output.GetBuffer(), 0, (int)output.Length); }
        }
        if (output.Length > 0) { throw new InvalidDataException("Update Engine 消息不完整。"); }
        return null;
    }

    private static async Task DrainErrorsAsync(StreamReader reader, EngineTrace trace, CancellationToken cancellation)
    {
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer, cancellation)) > 0) {
            trace.AddStderr(buffer, read);
        }
    }

    private sealed class EngineTrace
    {
        private readonly StringBuilder _stderr = new();

        internal int? ExitCode { get; set; }

        internal string? Code { get; set; }

        internal void AddStderr(char[] buffer, int count)
        {
            _stderr.Append(buffer, 0, count);
            if (_stderr.Length > MaxStderrChars) {
                _stderr.Remove(0, _stderr.Length - MaxStderrChars);
            }
        }

        internal string? Stderr => _stderr.Length == 0 ? null
            : _stderr.ToString().Trim().ReplaceLineEndings(" ") is { Length: > 0 } text ? text : null;

        internal string Describe() => string.Join(" ", new[] {
            ExitCode is int exit ? $"exit={exit}" : null,
            Code is null ? null : $"code={Code}",
            Stderr is null ? null : $"stderr={Stderr}"
        }.Where(part => part is not null));
    }
}
