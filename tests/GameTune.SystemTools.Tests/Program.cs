using System.Buffers.Binary;
using System.Net.NetworkInformation;
using GameTune.SystemTools;

if (args is ["--route-only"] && OperatingSystem.IsWindows())
{
    var routes = WindowsGatewayProbe.ReadRoutes(CancellationToken.None);
    Require(routes is { Length: > 0 }, "Could not read the actual Windows IPv4 routing table.");
    var target = new WindowsGatewayProbe().FindTarget(CancellationToken.None);
    Console.WriteLine(target is not null
        ? "PASS [actual Windows route lookup] Verified an on-link hardware gateway; no echo sent."
        : "PASS [actual Windows route lookup] Table read; no eligible gateway; no echo sent.");
    return;
}

// All echo tests use synthetic replies; the real transport is never invoked here.
TestRoutes();
await TestConsentAndCancellationAsync();
await TestResultSemanticsAsync();
await TestRouteChangesAsync();
await TestRunDeadlineAsync();
Console.WriteLine("PASS [synthetic] Route selection, opt-in, probe bounds, cancellation, and ICMP statistics.");

static void TestRoutes()
{
    const uint gateway = 0x0100000a; // 10.0.0.1, in Windows IPv4 DWORD byte order.
    const uint backup = 0x0200000a;
    var preferred = new Ipv4Route { InterfaceIndex = 5, NextHop = gateway, Metric = 12, Type = Ipv4Route.Indirect };
    var alternate = new Ipv4Route { InterfaceIndex = 7, NextHop = backup, Metric = 40, Type = Ipv4Route.Indirect };
    var onLink = new Ipv4Route { InterfaceIndex = 5, Destination = 10, Mask = 0x00ffffff, Type = Ipv4Route.Direct };
    var selected = new Ipv4NextHop(gateway, 5);
    Require(Ipv4RouteSelection.SelectDefault([onLink, alternate, preferred, preferred]) == selected,
        "The best effective metric among actual default routes should win; duplicates are not ambiguous.");
    Require(Ipv4RouteSelection.SelectDefault([alternate with { Metric = 12 }, preferred]) is null,
        "Equal best metrics on different paths must not result in an arbitrary probe.");
    Require(Ipv4RouteSelection.SelectDefault([alternate with { Metric = 12 }, preferred with { Metric = 10 }, preferred]) == selected,
        "An equal metric on lower-priority routes must not invalidate the clear best path.");
    Require(Ipv4RouteSelection.SelectDefault([preferred with { Type = Ipv4Route.Direct, NextHop = 0 }, alternate]) is null,
        "A preferred on-link default has no gateway; do not choose a different route.");
    Require(Ipv4RouteSelection.SelectDefault([preferred with { Metric = uint.MaxValue }, alternate]) is null,
        "An unranked default must not be silently ignored.");
    foreach (var address in new uint[] { 0, 0x0100007f, 0x010000e0, uint.MaxValue })
        Require(Ipv4RouteSelection.SelectDefault([preferred with { NextHop = address }]) is null,
            "Unspecified, loopback, multicast and limited broadcast targets must not be selected.");
    Require(Ipv4RouteSelection.SelectDefault([onLink]) is null, "No default route must mean no target.");

    Require(Ipv4RouteSelection.IsDirectUnicast(selected, onLink), "The verified path should be on-link and unicast.");
    Require(!Ipv4RouteSelection.IsDirectUnicast(selected, onLink with { InterfaceIndex = 7 })
        && !Ipv4RouteSelection.IsDirectUnicast(selected, onLink with { NextHop = backup })
        && !Ipv4RouteSelection.IsDirectUnicast(selected, onLink with { Mask = 0, Destination = 0 })
        && !Ipv4RouteSelection.IsDirectUnicast(selected, onLink with { Mask = uint.MaxValue, Destination = gateway })
        && !Ipv4RouteSelection.IsDirectUnicast(selected with { Address = 0xff00000a }, onLink)
        && !Ipv4RouteSelection.IsDirectUnicast(selected with { Address = 10 }, onLink),
        "Reject another interface, forwarded or default route, host routes, and subnet network/broadcast addresses.");
    Require(Ipv4RouteSelection.IsDirectUnicast(selected, onLink with { Mask = 0xfeffffff }),
        "Both host addresses of a /31 are valid unicast destinations.");

    const int rowSize = 56;
    var bytes = new byte[4 + 2 * rowSize];
    WriteDword(bytes, 0, 2);
    WriteDword(bytes, 4 + 3 * 4, gateway);
    WriteDword(bytes, 4 + 4 * 4, preferred.InterfaceIndex);
    WriteDword(bytes, 4 + 5 * 4, preferred.Type);
    WriteDword(bytes, 4 + 9 * 4, preferred.Metric);
    WriteDword(bytes, 4 + rowSize + 3 * 4, backup);
    var decoded = WindowsGatewayProbe.ParseRouteTable(bytes);
    Require(decoded is { Length: 2 } && decoded[0].Equals(preferred) && decoded[1].NextHop == backup,
        "The documented route layout and row stride should decode exactly.");
    Require(WindowsGatewayProbe.ParseRouteTable(bytes.AsSpan(0, bytes.Length - 1)) is null
        && WindowsGatewayProbe.ParseRouteTable(bytes.AsSpan(0, 3)) is null,
        "Truncated native data must not be read past its end.");
}

static async Task TestConsentAndCancellationAsync()
{
    var fake = new FakeProbe();
    var benchmark = new GatewayBenchmark(fake);
    using var preCancelled = new CancellationTokenSource();
    preCancelled.Cancel();
    var ignored = await benchmark.MeasureAsync(false, preCancelled.Token);
    Require(ignored == new GatewayReading(GatewayMeasurementStatus.NotRequested, null, null, null),
        "No opt-in is not an unavailable or failed measurement.");
    await ExpectCancellationAsync(benchmark.MeasureAsync(true, preCancelled.Token), preCancelled.Token);
    Require(fake.Discoveries == 0 && fake.Echoes.Count == 0, "Opt-out and pre-cancellation must do no platform work.");

    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    fake.Echo = async (_, token) =>
    {
        entered.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
        throw new InvalidOperationException("Synthetic echo should be cancelled.");
    };
    using var running = new CancellationTokenSource();
    var pending = benchmark.MeasureAsync(true, running.Token);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Require((await benchmark.MeasureAsync(true)).Status == GatewayMeasurementStatus.Unavailable,
        "The same service must not overlap two measurements.");
    running.Cancel();
    await ExpectCancellationAsync(pending, running.Token);
    Require(fake.Echoes.Count == 1, "Cancellation must stop further probes.");

    fake.Echo = (_, _) => Task.FromResult(new GatewayEcho(IPStatus.DestinationHostUnreachable));
    Require((await benchmark.MeasureAsync(true)).Status == GatewayMeasurementStatus.Unavailable
        && fake.Echoes.Count == 2, "A cancelled call must not leave the service locked.");
}

static async Task TestResultSemanticsAsync()
{
    GatewayEcho[] replies = [new(IPStatus.Success, 8), new(IPStatus.TimedOut), new(IPStatus.Success, 2),
        new(IPStatus.Success, 11), new(IPStatus.Success, 0), new(IPStatus.TimedOut)];
    var fake = new FakeProbe { Echo = (i, _) => Task.FromResult(replies[i]) };
    var mixed = await new GatewayBenchmark(fake).MeasureAsync(true);
    Require(mixed == new GatewayReading(GatewayMeasurementStatus.Completed, 5, 26d / 3, 200d / 6),
        "Preserve zero RTT and compute median, arrival-order jitter, and timeout loss.");
    Require(fake.Echoes.Count == 6 && fake.Discoveries == 6 && fake.Echoes.All(echo =>
        echo.Target == FakeProbe.Target && echo.Timeout == TimeSpan.FromMilliseconds(300)),
        "Use six bounded requests to the same gateway, each preceded by route revalidation.");

    var timeouts = await new GatewayBenchmark(new FakeProbe()).MeasureAsync(true);
    Require(timeouts == new GatewayReading(GatewayMeasurementStatus.Completed, null, null, 100),
        "Total ICMP timeout is measured, but RTT and jitter must remain unavailable.");

    var one = new FakeProbe { Echo = (i, _) => Task.FromResult(new GatewayEcho(i == 1 ? IPStatus.Success : IPStatus.TimedOut)) };
    var oneReply = await new GatewayBenchmark(one).MeasureAsync(true);
    Require(oneReply == new GatewayReading(GatewayMeasurementStatus.Completed, 0, null, 500d / 6),
        "One successful zero-RTT sample has no jitter.");

    var failure = new FakeProbe { Echo = (i, _) => i == 0 ? Task.FromResult(new GatewayEcho(IPStatus.Success, 5))
        : Task.FromException<GatewayEcho>(new PingException("Synthetic ICMP error.")) };
    Require((await new GatewayBenchmark(failure).MeasureAsync(true)) == Unavailable() && failure.Echoes.Count == 2,
        "An ICMP error must discard partial readings and stop, not be reported as loss.");
}

static async Task TestRouteChangesAsync()
{
    var missing = new FakeProbe { Discover = _ => null };
    Require((await new GatewayBenchmark(missing).MeasureAsync(true)) == Unavailable() && missing.Echoes.Count == 0,
        "An unverified route must not send an echo.");

    var changed = new FakeProbe { Discover = n => n == 0 ? FakeProbe.Target : FakeProbe.Target with { InterfaceLuid = 2 } };
    Require((await new GatewayBenchmark(changed).MeasureAsync(true)) == Unavailable() && changed.Echoes.Count == 1,
        "An interface change must stop the run before the next echo and discard partial samples.");
}

static async Task TestRunDeadlineAsync()
{
    var stalled = new FakeProbe
    {
        Echo = async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Synthetic echo should be ended by the run deadline.");
        }
    };
    var result = await new GatewayBenchmark(stalled).MeasureAsync(true).WaitAsync(TimeSpan.FromSeconds(7));
    Require(result == Unavailable() && stalled.Echoes.Count == 1,
        "The run deadline must stop a stalled echo without reporting it as a measured timeout.");
}

static GatewayReading Unavailable() => new(GatewayMeasurementStatus.Unavailable, null, null, null);

static void WriteDword(Span<byte> bytes, int offset, uint value) =>
    BinaryPrimitives.WriteUInt32LittleEndian(bytes[offset..], value);

static async Task ExpectCancellationAsync(Task<GatewayReading> pending, CancellationToken token)
{
    try
    {
        await pending.WaitAsync(TimeSpan.FromSeconds(2));
    }
    catch (OperationCanceledException ex) when (ex.CancellationToken == token)
    {
        return;
    }

    throw new InvalidOperationException("Measurement did not propagate caller cancellation.");
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

internal sealed class FakeProbe : IGatewayProbe
{
    internal static readonly GatewayTarget Target = new(0x0100000a, 5, 1);
    internal Func<int, GatewayTarget?> Discover { get; init; } = _ => Target;
    internal Func<int, CancellationToken, Task<GatewayEcho>> Echo { get; set; } =
        (_, _) => Task.FromResult(new GatewayEcho(IPStatus.TimedOut));
    internal int Discoveries { get; private set; }
    internal List<(GatewayTarget Target, TimeSpan Timeout)> Echoes { get; } = [];

    public GatewayTarget? FindTarget(CancellationToken token) => Discover(Discoveries++);

    public Task<GatewayEcho> PingAsync(GatewayTarget target, TimeSpan timeout, CancellationToken token)
    {
        Echoes.Add((target, timeout));
        return Echo(Echoes.Count - 1, token);
    }
}
