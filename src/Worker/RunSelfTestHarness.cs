using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading.Channels;
using Protocol;

namespace Worker;

// Serves a real WorkerHost over an in-process pipe; Plan Items run through scripted executions.
internal sealed class RunHarness : IAsyncDisposable
{
    internal static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);
    internal static readonly string ProfileDigest = "sha256:" + new string('a', 64);
    internal static readonly ProjectProvenance Project = new("test", "1", 1, "test");

    private readonly CancellationTokenSource _shutdown = new();
    private Channel<WireEnvelope> _responses = null!;
    private readonly object _gate = new();
    private readonly List<WorkerSnapshot> _states = [];
    private readonly List<WorkerLogEntry> _logs = [];
    private TaskCompletionSource _eventArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private NamedPipeServerStream _server = null!;
    private ProtocolConnection _gui = null!;
    private ProtocolConnection _worker = null!;
    private Task _receiving = Task.CompletedTask;
    private readonly Channel<bool> _connections = Channel.CreateUnbounded<bool>();
    private Task? _workerLoop;

    private RunHarness(Guid workerId, TelemetryOptions? telemetry,
        Func<LaunchManifest, Func<Guid, IReadOnlyList<WorkerLogEntry>>, IRunTelemetry?>? createTelemetry,
        string projectRoot)
    {
        Executions = new ScriptedExecutionFactory();
        var manifest = new LaunchManifest(ProtocolConstants.LaunchContextVersion, workerId, ProfileDigest,
            projectRoot, Project, new Win32ControllerDefinition("test", "class", "window", "Cache", "Send", "Send"),
            [], new AgentDefinition("python.exe", [], "C:\\dummy")) { Telemetry = telemetry };
        Host = new WorkerHost(new WorkerArguments(workerId, "test", "C:\\dummy"), manifest,
            Executions.Create,
            _ => Task.FromResult((ReadinessStatus, ReadinessFailure)),
            options => {
                if (FrameworkOptionsFailure is not null) {
                    throw FrameworkOptionsFailure;
                }
                AppliedFrameworkOptions.Add(options);
                OptionsApplied.TrySetResult();
            },
            createTelemetry ?? ((_, _) => null));
        Executions.Probe = Host.GetSnapshot;
        Executions.TaskerEvent = Host.ReportTaskerEvent;
        Executions.AgentStarted = Host.ReportAgentStarted;
    }

    internal List<MaaFrameworkOptions> AppliedFrameworkOptions { get; } = [];

    internal Exception? FrameworkOptionsFailure { get; set; }

    internal WorkerHost Host { get; }

    internal ScriptedExecutionFactory Executions { get; }

    internal RecordingStream Wire { get; private set; } = null!;

    internal Task Serving { get; private set; } = Task.CompletedTask;

    internal TaskCompletionSource OptionsApplied { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void DisconnectGui() => _gui.Close();

    internal async Task WritePartialRequestAsync(WireEnvelope request)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(request, ProtocolJson.Options);
        var fragment = new byte[sizeof(uint) + 1];
        BinaryPrimitives.WriteUInt32LittleEndian(fragment, (uint)payload.Length);
        fragment[^1] = payload[0];
        await _server.WriteAsync(fragment, _shutdown.Token);
    }

    internal ProtocolConnection WorkerConnection => _worker;

    internal async Task WaitForConnectionAsync()
    {
        var connected = _connections.Reader.ReadAsync(_shutdown.Token).AsTask();
        // A fatal exception from the real Worker loop must fail the test immediately.
        var completed = await Task.WhenAny(connected, _workerLoop!).WaitAsync(WaitLimit);
        await completed;
        RunSelfTests.Expect(!_workerLoop!.IsCompleted, "Worker 在重连前退出。");
    }

    private async Task ServeTestPipeAsync(CancellationToken cancellationToken)
    {
        await _receiving.WaitAsync(WaitLimit);
        await ConnectAsync();
        _connections.Writer.TryWrite(true);
        try {
            await Host.ServeConnectionAsync(_worker, cancellationToken);
        } finally {
            await _worker.DisposeAsync();
        }
    }

    internal DependencyStatus ReadinessStatus { get; set; } = Dependencies;

    internal StructuredReason? ReadinessFailure { get; set; }

    internal static DependencyStatus Dependencies
    {
        get
        {
            var ok = new DependencyCheck(true, "test", null);
            return new DependencyStatus(DateTime.UtcNow, "test", "test", ok, ok, ok);
        }
    }

    internal static async Task<RunHarness> CreateAsync(bool initialize = true, TelemetryOptions? telemetry = null,
        Func<LaunchManifest, Func<Guid, IReadOnlyList<WorkerLogEntry>>, IRunTelemetry?>? createTelemetry = null,
        string projectRoot = "C:\\dummy", bool reconnect = false)
    {
        var harness = new RunHarness(Guid.NewGuid(), telemetry, createTelemetry, projectRoot);
        if (reconnect) {
            harness._workerLoop = harness.Host.RunAsync(harness._shutdown.Token, harness.ServeTestPipeAsync);
            await harness.WaitForConnectionAsync();
        } else {
            await harness.ConnectAsync();
            harness.Serving = harness.Host.ServeConnectionAsync(harness._worker, harness._shutdown.Token);
            if (initialize) {
                await harness.Host.InitializeAsync(CancellationToken.None);
            }
        }
        return harness;
    }

    private async Task ConnectAsync()
    {
        var name = $"Gui.Run.SelfTest.{Guid.NewGuid():N}";
        _server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var connected = _server.WaitForConnectionAsync(_shutdown.Token);
        await client.ConnectAsync(_shutdown.Token);
        await connected;
        Wire = new RecordingStream(client);
        Executions.Wire = Wire;
        _gui = new ProtocolConnection(_server);
        _worker = new ProtocolConnection(Wire);
        _responses = Channel.CreateUnbounded<WireEnvelope>();
        _receiving = Task.Run(ReceiveAsync);
    }

    private async Task ReceiveAsync()
    {
        try {
            while (await _gui.ReadAsync(_shutdown.Token) is { } message) {
                if (message.MessageType == ProtocolMessageTypes.Response) {
                    await _responses.Writer.WriteAsync(message, _shutdown.Token);
                } else {
                    TaskCompletionSource arrived;
                    lock (_gate) {
                        if (message.Operation == ProtocolOperations.LogEntry) {
                            _logs.Add(ProtocolJson.Deserialize<LogEntryEvent>(message.Data).Entry);
                        } else {
                            _states.Add(ProtocolJson.Deserialize<StateChangedEvent>(message.Data).Snapshot);
                        }
                        arrived = _eventArrived;
                        _eventArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                    arrived.TrySetResult();
                }
            }
        } catch (Exception) {
            // The connection ends with the test; requests still waiting then fail on the completed channel.
        } finally {
            _responses.Writer.TryComplete();
        }
    }

    internal Task<WireEnvelope> RequestAsync<T>(string operation, T data) =>
        RequestAsync(WireEnvelope.Request(operation, Guid.NewGuid(), data));

    internal async Task<WireEnvelope> RequestAsync(WireEnvelope request)
    {
        await _gui.WriteAsync(request, _shutdown.Token);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        limit.CancelAfter(WaitLimit);
        var response = await _responses.Reader.ReadAsync(limit.Token);
        RunSelfTests.Expect(response.RequestId == request.RequestId, $"{request.Operation} 响应与请求不匹配。");
        return response;
    }

    internal async Task<string> StartAsync(RunStartRequest request) =>
        Outcome<RunStartResponse>(await RequestAsync(ProtocolOperations.RunStart, request), r => r.Disposition);

    internal async Task<string> StopAsync(Guid runId) =>
        Outcome<RunStopResponse>(
            await RequestAsync(ProtocolOperations.RunStop, new RunStopRequest(runId)), r => r.Disposition);

    internal async Task<WorkerSnapshot> SnapshotAsync() => (await QuerySnapshotAsync()).Snapshot;

    internal async Task<GetSnapshotResponse> QuerySnapshotAsync(Guid? runId = null)
    {
        var response = await RequestAsync(ProtocolOperations.WorkerGetSnapshot, new GetSnapshotRequest(runId));
        RunSelfTests.Expect(response.Success == true, "worker.getSnapshot 失败。");
        return ProtocolJson.Deserialize<GetSnapshotResponse>(response.Data);
    }

    // Responses carry either the disposition or the error code, so one string covers both outcomes.
    private static string Outcome<T>(WireEnvelope response, Func<T, string> disposition) =>
        response.Success == true ? disposition(ProtocolJson.Deserialize<T>(response.Data))
            : "error:" + response.Error?.Code;

    // A later state may replace an earlier one in the event channel, so callers wait for states that stay true.
    internal Task<WorkerSnapshot> WaitForStateAsync(Func<WorkerSnapshot, bool> condition, string description) =>
        WaitForEventAsync(() => _states.LastOrDefault(condition), description);

    internal Task<WorkerLogEntry> WaitForLogAsync(Func<WorkerLogEntry, bool> condition, string description) =>
        WaitForEventAsync(() => _logs.FirstOrDefault(condition), description);

    private async Task<T> WaitForEventAsync<T>(Func<T?> find, string description) where T : class
    {
        using var limit = new CancellationTokenSource(WaitLimit);
        while (true) {
            Task arrived;
            lock (_gate) {
                if (find() is { } found) {
                    return found;
                }
                arrived = _eventArrived.Task;
            }
            try {
                await arrived.WaitAsync(limit.Token);
            } catch (OperationCanceledException) {
                throw new TimeoutException($"等待状态超时：{description}");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Executions.ReleaseAll();
        _shutdown.Cancel();
        try {
            await Task.WhenAll(_workerLoop ?? Serving, _receiving).WaitAsync(WaitLimit);
        } catch (Exception) {
            // Tests that expect a particular connection outcome await Serving themselves.
        }
        if (_workerLoop is null) {
            Host.DisposeTelemetry();
        }
        await _gui.DisposeAsync();
        await _worker.DisposeAsync();
        _shutdown.Dispose();
    }

}

// Creates scripted executions. Each execution call probes the Worker state lock from another thread:
// Monitor is reentrant, so only a second thread can show that the caller does not hold the lock.
internal sealed class ScriptedExecutionFactory
{
    private static readonly TimeSpan LockProbeLimit = TimeSpan.FromSeconds(10);

    private readonly object _gate = new();
    private readonly List<ScriptedExecution> _created = [];
    private readonly List<string> _violations = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Func<WorkerSnapshot> Probe { get; set; } = null!;

    internal RecordingStream Wire { get; set; } = null!;

    // Where a MaaFramework callback goes in the Worker, so scripted Plan Items can report node events.
    internal Action<Guid, string, string, bool?> TaskerEvent { get; set; } = null!;

    internal Action<Guid, int> AgentStarted { get; set; } = null!;

    internal bool StopFails { get; set; }

    // Plan Items whose execution cannot be created; the factory throws for them.
    internal Func<RunPlanItem, bool>? FailCreate { get; set; }

    internal IReadOnlyList<string> Violations
    {
        get
        {
            lock (_gate) {
                return _violations.ToArray();
            }
        }
    }

    internal IReadOnlyList<ScriptedExecution> Created
    {
        get
        {
            lock (_gate) {
                return _created.ToArray();
            }
        }
    }

    internal IPlanItemExecution Create(Guid runId, RunPlanItem item, Action onRunning)
    {
        if (FailCreate?.Invoke(item) == true) {
            throw new InvalidOperationException($"scripted creation failure for {item.TaskName}");
        }
        var execution = new ScriptedExecution(this, item, onRunning);
        lock (_gate) {
            _created.Add(execution);
        }
        return execution;
    }

    // Returns once ExecuteAsync has been called for the Plan Item, which happens only after its commit.
    internal async Task<ScriptedExecution> ExecutingAsync(Guid planItemId)
    {
        using var limit = new CancellationTokenSource(RunHarness.WaitLimit);
        while (true) {
            Task changed;
            lock (_gate) {
                if (_created.FirstOrDefault(execution => execution.Item.PlanItemId == planItemId
                    && execution.ExecuteCalled) is { } found) {
                    return found;
                }
                changed = _changed.Task;
            }
            try {
                await changed.WaitAsync(limit.Token);
            } catch (OperationCanceledException) {
                throw new TimeoutException($"Plan Item {planItemId} 未开始执行。");
            }
        }
    }

    // Records a call to an execution member and reports a violation when the state lock was held during it.
    // observe sees the probed snapshot (null when the probe was blocked) before waiters are released.
    internal void ProbeLock(ScriptedExecution execution, string member, Action<WorkerSnapshot?>? observe = null)
    {
        var probe = Task.Factory.StartNew(Probe, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var released = probe.Wait(LockProbeLimit);
        TaskCompletionSource changed;
        lock (_gate) {
            observe?.Invoke(released ? probe.Result : null);
            if (!released) {
                _violations.Add($"{member}:{execution.Item.TaskName}");
            }
            changed = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        changed.TrySetResult();
    }

    internal void ReleaseAll()
    {
        foreach (var execution in Created) {
            execution.Release();
        }
    }
}

internal sealed class ScriptedExecution : IPlanItemExecution
{
    private readonly ScriptedExecutionFactory _owner;
    private readonly Action _onRunning;
    private readonly TaskCompletionSource<RuntimeExecutionResult> _result =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopCalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _requestStops;
    private int _stops;
    private volatile bool _executeCalled;

    internal ScriptedExecution(ScriptedExecutionFactory owner, RunPlanItem item, Action onRunning)
    {
        _owner = owner;
        Item = item;
        _onRunning = onRunning;
    }

    internal RunPlanItem Item { get; }

    internal bool ExecuteCalled => _executeCalled;

    internal int RequestStops => Volatile.Read(ref _requestStops);

    internal int Stops => Volatile.Read(ref _stops);

    internal WorkerSnapshot? SnapshotAtExecute { get; private set; }

    // Both keep what had been written at the first call, which is the one the ordering contract is about.
    internal IReadOnlyList<WireEnvelope>? WrittenAtRequestStop { get; private set; }

    internal IReadOnlyList<WireEnvelope>? WrittenAtStop { get; private set; }

    public Task<RuntimeExecutionResult> ExecuteAsync(CancellationToken cancellationToken)
    {
        _owner.ProbeLock(this, "ExecuteAsync", snapshot =>
        {
            SnapshotAtExecute = snapshot;
            _executeCalled = true;
        });
        return _result.Task;
    }

    public void RequestStop()
    {
        WrittenAtRequestStop ??= _owner.Wire.Frames();
        Interlocked.Increment(ref _requestStops);
        _owner.ProbeLock(this, "RequestStop");
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        WrittenAtStop ??= _owner.Wire.Frames();
        Interlocked.Increment(ref _stops);
        _owner.ProbeLock(this, "StopAsync");
        _stopCalled.TrySetResult();
        return _owner.StopFails
            ? Task.FromException(new StopConfirmationException("scripted stop confirmation failure"))
            : Task.CompletedTask;
    }

    internal Task StopCalled => _stopCalled.Task;

    internal async Task StopCalledAsync()
    {
        try {
            await _stopCalled.Task.WaitAsync(RunHarness.WaitLimit);
        } catch (TimeoutException) {
            throw new TimeoutException($"{Item.TaskName} 未调用 StopAsync。");
        }
    }

    internal void Complete(RuntimeExecutionResult result) => _result.TrySetResult(result);

    internal void ReportAgent(int processId) => _owner.AgentStarted(Item.PlanItemId, processId);

    // A MaaFramework callback as WorkerRuntimeExecution forwards it: the focus is parsed once, then reported.
    internal void Emit(string message, object details)
    {
        var json = JsonSerializer.Serialize(details, ProtocolJson.Options);
        _owner.TaskerEvent(Item.PlanItemId, message, json, MaaRunLogFormatter.Read(message, json).Trace);
    }

    internal void Complete(RuntimeExecutionOutcome outcome, string? errorCode = null) =>
        _result.TrySetResult(new RuntimeExecutionResult(outcome,
            ProtocolJson.ToElement(new { scripted = outcome.ToString(), item = Item.TaskName }),
            errorCode is null ? null : new StructuredReason(errorCode, $"scripted {errorCode}")));

    // Breaks the contract that ExecuteAsync reports failures as a result.
    internal void Throw(Exception exception) => _result.TrySetException(exception);

    // The MaaFramework callback thread reports Running; a dedicated thread stands in for it.
    internal void ReportRunning()
    {
        var thread = new Thread(() => _onRunning()) { IsBackground = true, Name = "scripted-maa-callback" };
        thread.Start();
        RunSelfTests.Expect(thread.Join(RunHarness.WaitLimit), $"{Item.TaskName} 的 onRunning 未在时限内返回。");
    }

    internal void Release() =>
        _result.TrySetResult(new RuntimeExecutionResult(RuntimeExecutionOutcome.Failed, null,
            new StructuredReason("SelfTestEnded", "self-test released the execution")));
}

// Records what the Worker has completely written, so ordering checks need no reads on the GUI side.
internal sealed class RecordingStream(Stream inner) : Stream
{
    private readonly object _gate = new();
    private readonly MemoryStream _written = new();

    internal Func<IReadOnlyList<WireEnvelope>, bool>? FailWhen { get; set; }

    // Returns a task to wait for before the given bytes are written, or null to write them at once.
    internal Func<ReadOnlyMemory<byte>, Task?>? HoldWrite { get; set; }
    internal Func<int, Task?>? HoldRead { get; set; }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    internal IReadOnlyList<WireEnvelope> Frames()
    {
        byte[] bytes;
        lock (_gate) {
            bytes = _written.ToArray();
        }
        var frames = new List<WireEnvelope>();
        var offset = 0;
        while (bytes.Length - offset >= sizeof(uint)) {
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
            if (bytes.Length - offset - sizeof(uint) < length) {
                break;
            }
            frames.Add(JsonSerializer.Deserialize<WireEnvelope>(
                bytes.AsSpan(offset + sizeof(uint), length), ProtocolJson.Options)!);
            offset += sizeof(uint) + length;
        }
        return frames;
    }

    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (FailWhen?.Invoke(Frames()) == true) {
            throw new IOException("scripted write failure");
        }
        if (HoldWrite?.Invoke(buffer) is { } hold) {
            await hold;
        }
        await inner.WriteAsync(buffer, cancellationToken);
        lock (_gate) {
            _written.Write(buffer.Span);
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (HoldRead?.Invoke(buffer.Length) is { } hold) {
            await hold.WaitAsync(cancellationToken);
        }
        return await inner.ReadAsync(buffer, cancellationToken);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        inner.ReadAsync(buffer, offset, count, cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override void Flush() => inner.Flush();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) {
            inner.Dispose();
        }
        base.Dispose(disposing);
    }
}
