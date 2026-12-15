using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using GameTune.Maintenance;

var tests = new (string Name, Func<Task> Run)[]
{
    ("Strict operation and result protocol", Protocol),
    ("Protected installer ACL policy", AclPolicy),
    ("Invalid and pre-cancelled operations never create a session", RejectedBeforeLaunch),
    ("Elevation decline never starts exchange", Declined),
    ("Cancellation or timeout while UAC is pending disposes start gate", PendingApproval),
    ("Cancellation after launch closes exchange", CancelDuringExchange),
    ("Production pipe can be created without elevation", CreateProductionPipe),
    ("Wrong pipe peer never gets the start gate", RejectWrongPeer),
    ("Matching OS pipe PID can return a fixed result", AuthenticatedResult),
};

foreach (var (name, run) in tests)
{
    await run();
    Console.WriteLine("PASS " + name);
}

static Task Protocol()
{
    Equal("dism-check-health", WorkerProtocol.Token(WindowsHealthOperation.DismCheckHealth));
    Equal("dism-scan-health", WorkerProtocol.Token(WindowsHealthOperation.DismScanHealth));
    Equal("sfc-verify-only", WorkerProtocol.Token(WindowsHealthOperation.SfcVerifyOnly));
    Equal<string?>(null, WorkerProtocol.Token((WindowsHealthOperation)4));
    Equal(new WindowsHealthResult(WindowsHealthStatus.Completed, 0), WorkerProtocol.DecodeResult(Frame(1, 0)));
    Equal(new WindowsHealthResult(WindowsHealthStatus.NonZeroExit, 0x800F081F), WorkerProtocol.DecodeResult(Frame(1, 0x800F081F)));
    Equal(new WindowsHealthResult(WindowsHealthStatus.Unavailable), WorkerProtocol.DecodeResult(Frame(2, 0)));
    Equal(new WindowsHealthResult(WindowsHealthStatus.TimedOut), WorkerProtocol.DecodeResult(Frame(3, 0)));
    var failed = new WindowsHealthResult(WindowsHealthStatus.Failed);
    Equal(failed, WorkerProtocol.DecodeResult(Frame(4, 0)));
    Equal(failed, WorkerProtocol.DecodeResult(Frame(3, 1)));
    Equal(failed, WorkerProtocol.DecodeResult(Frame(99, 0)));
    Equal(failed, WorkerProtocol.DecodeResult(Frame(1, 0).AsSpan(0, 7)));
    Equal(failed, WorkerProtocol.DecodeResult([.. Frame(1, 0), 0]));
    return Task.CompletedTask;
}

static Task AclPolicy()
{
    static bool Check(string sddl, bool root = false) => ProtectedInstall.IsProtected(new RawSecurityDescriptor(sddl), root);
    Equal(true, Check("O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FRFX;;;BU)(A;OICIIO;GA;;;CO)"));
    Equal(false, Check("O:BUD:P(A;;FA;;;BA)"));
    Equal(false, Check("O:BAD:NO_ACCESS_CONTROL"));
    Equal(false, Check("O:BA"));
    Equal(false, Check("O:BAD:(A;;GA;;;WD)"));
    Equal(false, Check("O:BAD:(A;;GW;;;BU)"));
    Equal(false, Check("O:BAD:(A;;WD;;;AU)"));
    Equal(false, Check("O:BAD:(A;;WO;;;AU)"));
    Equal(false, Check("O:BAD:(A;;0x40;;;AU)", root: true));
    Equal(false, Check("O:BAD:(A;;0x100;;;AU)", root: true));
    Equal(false, Check("O:BAD:(A;;0x04;;;AU)"));
    Equal(true, Check("O:BAD:(A;;0x04;;;AU)", root: true));
    return Task.CompletedTask;
}

static async Task RejectedBeforeLaunch()
{
    var executor = new WindowsHealthExecutor(() => throw new Exception("Unexpected session"), TimeSpan.FromSeconds(1));
    Equal(WindowsHealthStatus.InvalidOperation, (await executor.ExecuteAsync((WindowsHealthOperation)0)).Status);
    Equal(WindowsHealthStatus.Cancelled, (await executor.ExecuteAsync(WindowsHealthOperation.SfcVerifyOnly, new(true))).Status);
}

static async Task Declined()
{
    var session = new StubSession();
    session.Launch.SetResult(new WorkerLaunch(0, WindowsHealthStatus.ElevationDeclined));
    Equal(WindowsHealthStatus.ElevationDeclined, (await Executor(session).ExecuteAsync(WindowsHealthOperation.SfcVerifyOnly)).Status);
    Equal(WindowsHealthOperation.SfcVerifyOnly, session.Operation);
    Equal(false, session.Exchanged.Task.IsCompleted);
    Equal(true, session.Closed);
}

static async Task PendingApproval()
{
    foreach (var cancel in new[] { true, false })
    {
        var session = new StubSession();
        var executor = Executor(session, cancel ? TimeSpan.FromSeconds(5) : TimeSpan.FromMilliseconds(250));
        using var source = new CancellationTokenSource();
        var run = executor.ExecuteAsync(WindowsHealthOperation.DismScanHealth, source.Token);
        await session.LaunchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (cancel) source.Cancel();
        Equal(cancel ? WindowsHealthStatus.Cancelled : WindowsHealthStatus.TimedOut,
            (await run.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Equal(true, session.Closed);
        Equal(WindowsHealthStatus.Busy, (await executor.ExecuteAsync(WindowsHealthOperation.DismCheckHealth)).Status);
        session.Launch.SetResult(new WorkerLaunch(123, WindowsHealthStatus.Failed));
        Equal(WindowsHealthStatus.ElevationDeclined, await WaitForSlot());
        Equal(false, session.Exchanged.Task.IsCompleted);
    }
}

static async Task CancelDuringExchange()
{
    var session = new StubSession();
    session.Launch.SetResult(new WorkerLaunch(123, WindowsHealthStatus.Failed));
    using var source = new CancellationTokenSource();
    var run = Executor(session).ExecuteAsync(WindowsHealthOperation.DismCheckHealth, source.Token);
    Equal(123u, await session.Exchanged.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    source.Cancel();
    Equal(WindowsHealthStatus.Cancelled, (await run.WaitAsync(TimeSpan.FromSeconds(5))).Status);
    Equal(true, session.Closed);
}

static Task CreateProductionPipe()
{
    using var session = HealthSession.Create();
    Equal(true, session.PipeName.StartsWith(WorkerProtocol.PipePrefix, StringComparison.Ordinal));
    return Task.CompletedTask;
}

static async Task RejectWrongPeer()
{
    using var fixture = new PipeFixture();
    using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var exchange = fixture.Session.ExchangeAsync((uint)Environment.ProcessId + 1, timer.Token);
    await fixture.Peer.ConnectAsync(timer.Token);
    Equal(WindowsHealthStatus.Failed, (await exchange).Status);
    fixture.Session.Dispose();
    Equal(0, await fixture.Peer.ReadAsync(new byte[1], timer.Token));
}

static async Task AuthenticatedResult()
{
    using var fixture = new PipeFixture();
    using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var exchange = fixture.Session.ExchangeAsync((uint)Environment.ProcessId, timer.Token);
    await fixture.Peer.ConnectAsync(timer.Token);
    var gate = new byte[1];
    await fixture.Peer.ReadExactlyAsync(gate, timer.Token);
    Equal(WorkerProtocol.StartGate, gate[0]);
    await fixture.Peer.WriteAsync(Frame(1, 17), timer.Token);
    Equal(new WindowsHealthResult(WindowsHealthStatus.NonZeroExit, 17), await exchange);
}

static WindowsHealthExecutor Executor(StubSession session, TimeSpan? timeout = null) =>
    new(() => session, timeout ?? TimeSpan.FromSeconds(5));

static async Task<WindowsHealthStatus> WaitForSlot()
{
    var session = new StubSession();
    session.Launch.SetResult(new WorkerLaunch(0, WindowsHealthStatus.ElevationDeclined));
    var executor = Executor(session);
    using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    while (true)
    {
        var status = (await executor.ExecuteAsync(WindowsHealthOperation.DismCheckHealth, timer.Token)).Status;
        if (status != WindowsHealthStatus.Busy) return status;
        await Task.Delay(10, timer.Token);
    }
}

static byte[] Frame(uint status, uint code)
{
    var data = new byte[8];
    BinaryPrimitives.WriteUInt32LittleEndian(data, status);
    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), code);
    return data;
}

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"Expected {expected}; got {actual}");
}

sealed class StubSession : IHealthSession
{
    public TaskCompletionSource<WorkerLaunch> Launch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource LaunchEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<uint> Exchanged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public WindowsHealthOperation Operation { get; private set; }
    public bool Closed { get; private set; }

    public Task<WorkerLaunch> LaunchAsync(WindowsHealthOperation operation, CancellationToken cancellationToken)
    {
        Operation = operation;
        LaunchEntered.SetResult();
        return Launch.Task;
    }

    public async Task<WindowsHealthResult> ExchangeAsync(uint workerPid, CancellationToken cancellationToken)
    {
        Exchanged.SetResult(workerPid);
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new Exception("Expected exchange cancellation");
    }

    public void Dispose() => Closed = true;
}

sealed class PipeFixture : IDisposable
{
    public HealthSession Session { get; }
    public NamedPipeClientStream Peer { get; }

    public PipeFixture()
    {
        // The test runner can carry restriction SIDs not on the production ACL. Use a disposable pipe to test PID framing.
        var name = "GameTune.Maintenance.Tests." + Guid.NewGuid().ToString("N");
        var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        Session = new HealthSession(name, pipe);
        Peer = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous,
            System.Security.Principal.TokenImpersonationLevel.Anonymous);
    }

    public void Dispose() { Peer.Dispose(); Session.Dispose(); }
}
