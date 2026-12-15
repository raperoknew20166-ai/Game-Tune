using System.Buffers.Binary;
using System.Runtime.InteropServices;
using GameTune.Telemetry;

internal static class Program
{
    private const uint Core = 0;
    private const uint Package = 3;
    private const ulong HighBit = 1UL << 63;

    private static async Task Main(string[] args)
    {
        TestTopology();
        TestMalformedRecords();
        TestNativeRead();
        await TestCancellationAsync();
        Console.WriteLine("PASS [synthetic] CPU topology, malformed data, bounded reads, and cancellation.");

        if (args is ["--live"])
            await TestLiveReadAsync();
        else if (args.Length != 0)
            throw new ArgumentException("Only --live is supported.");
    }

    private static void TestTopology()
    {
        var topology = CpuTopologyParser.Parse(Join(
            Processor(Package, 0, (0, 3), (1, HighBit)),
            Processor(Core, 7, (0, 3)),
            Record(0xabcd, 24),
            Processor(Core, 0, (1, HighBit)),
            Processor(Core, 2, (0, 4)),
            Processor(Package, 0, (0, 4))));

        Require(topology is { PackageCount: 2, PhysicalCoreCount: 3, LogicalProcessorCount: 4, ProcessorGroupCount: 2 },
            "Incorrect counts for synthetic hybrid, multi-package topology.");
        Require(topology!.Cores[0] is { ProcessorGroup: 0, LogicalProcessorMask: 3, EfficiencyClass: 7,
            LogicalProcessorCount: 2, HasSimultaneousMultithreading: true }, "SMT or class was not preserved.");
        Require(topology.Cores[1] is { ProcessorGroup: 1, LogicalProcessorMask: HighBit, EfficiencyClass: 0,
            LogicalProcessorCount: 1, HasSimultaneousMultithreading: false }, "64-bit mask or zero class was not preserved.");

        var wide = Enumerable.Range(0, 64).Select(index => Processor(Core, 0, (0, 1UL << index)))
            .Append(Processor(Core, 0, (1, 1)))
            .Append(Processor(Package, 0, (0, ulong.MaxValue), (1, 1)));
        Require(CpuTopologyParser.Parse(Join(wide.ToArray())) is
            { PackageCount: 1, PhysicalCoreCount: 65, LogicalProcessorCount: 65, ProcessorGroupCount: 2 },
            "Repeated bit numbers across groups must represent distinct logical processors.");
    }

    private static void TestMalformedRecords()
    {
        var core = Processor(Core, 0, (0, 1));
        var package = Processor(Package, 0, (0, 1));
        var badLength = Record(Package, 48);
        BinaryPrimitives.WriteUInt32LittleEndian(badLength.AsSpan(4), uint.MaxValue);
        var shortLength = Record(0xabcd, 8);
        BinaryPrimitives.WriteUInt32LittleEndian(shortLength.AsSpan(4), 7);

        foreach (var fixture in new[]
        {
            Array.Empty<byte>(), core, package, Join(core, package, [0]), Join(core, package[..^1]),
            Join(core, badLength), Join(core, package, shortLength),
            Join(Processor(Core, 0), package), Join(Processor(Core, 0, (0, 0)), package),
            Join(Processor(Core, 0, (0, 1), (1, 1)), Processor(Package, 0, (0, 1), (1, 1))),
            Join(core, core, package), Join(core, package, package),
            Join(core, Processor(Package, 0, (0, 1), (0, 1))),
            Join(core, Processor(Package, 0, (1, 1))), Join(core, Processor(Package, 0, (0, 3))),
            Join(Processor(Core, 0, (0, 3)), package, Processor(Package, 0, (0, 2)))
        })
        {
            Require(CpuTopologyParser.Parse(fixture) is null, "Malformed topology did not fail closed.");
        }
    }

    private static void TestNativeRead()
    {
        var fixture = Join(Processor(Core, 0, (0, 1)), Processor(Package, 0, (0, 1)));
        int calls = 0;
        var result = Read((byte[]? buffer, ref uint length, out int error) =>
        {
            Require(length == (buffer?.Length ?? 0), "Incorrect input buffer size.");
            error = WindowsTelemetryReader.InsufficientBuffer;
            switch (++calls)
            {
                case 1:
                    Require(buffer is null, "The size probe must not supply a buffer.");
                    length = 8;
                    return false;
                case 2:
                    Require(buffer?.Length == 8, "First fill must use the probed size.");
                    length = (uint)fixture.Length + 16;
                    return false;
                case 3:
                    Require(buffer?.Length == fixture.Length + 16, "Retry must use the updated size.");
                    fixture.CopyTo(buffer!, 0);
                    length = (uint)fixture.Length;
                    error = 0;
                    return true;
                default:
                    throw new InvalidOperationException("Unexpected extra native call.");
            }
        });

        Require(calls == 3 && result is { Status: CpuTopologyStatus.Available, UnavailableReason: null,
            Win32ErrorCode: null, Topology.LogicalProcessorCount: 1 }, "The resized read did not succeed.");

        AssertUnavailable(Read((byte[]? _, ref uint _, out int error) =>
        {
            error = 5;
            return false;
        }), CpuTopologyUnavailableReason.NativeCallFailed, 5);

        foreach (uint size in new uint[] { 0, WindowsTelemetryReader.MaxBufferBytes + 1 })
        {
            AssertUnavailable(Read((byte[]? buffer, ref uint length, out int error) =>
            {
                Require(buffer is null, "Invalid size must not allocate a buffer.");
                length = size;
                error = WindowsTelemetryReader.InsufficientBuffer;
                return false;
            }), size == 0 ? CpuTopologyUnavailableReason.InvalidData : CpuTopologyUnavailableReason.BufferLimitExceeded);
        }

        calls = 0;
        AssertUnavailable(Read((byte[]? _, ref uint length, out int error) =>
        {
            calls++;
            length += 8;
            error = WindowsTelemetryReader.InsufficientBuffer;
            return false;
        }), CpuTopologyUnavailableReason.BufferSizeUnstable);
        Require(calls == 1 + WindowsTelemetryReader.MaxFillAttempts, "Growth retries must stay bounded.");

        AssertUnavailable(Read((byte[]? buffer, ref uint length, out int error) =>
        {
            if (buffer is null)
                length = 8;
            error = WindowsTelemetryReader.InsufficientBuffer;
            return false;
        }), CpuTopologyUnavailableReason.InvalidData);

        AssertUnavailable(Read((byte[]? buffer, ref uint length, out int error) =>
        {
            if (buffer is null)
            {
                length = 8;
                error = WindowsTelemetryReader.InsufficientBuffer;
                return false;
            }

            length++;
            error = 0;
            return true;
        }), CpuTopologyUnavailableReason.InvalidData);
    }

    private static async Task TestCancellationAsync()
    {
        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        await ExpectCancellationAsync(() => new WindowsTelemetryReader().ReadCpuTopologyAsync(preCancelled.Token),
            preCancelled.Token);

        using var inFlight = new CancellationTokenSource();
        await ExpectCancellationAsync(() => Task.Run(() => WindowsTelemetryReader.ReadCpuTopology(
            (byte[]? buffer, ref uint length, out int error) =>
            {
                if (buffer is not null)
                    inFlight.Cancel();
                length = 8;
                error = WindowsTelemetryReader.InsufficientBuffer;
                return false;
            }, inFlight.Token)), inFlight.Token);
    }

    private static async Task TestLiveReadAsync()
    {
        var result = await new WindowsTelemetryReader().ReadCpuTopologyAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var topology = result.Topology ?? throw new InvalidOperationException(
            $"Live topology unavailable: {result.UnavailableReason} ({result.Win32ErrorCode}).");

        Require(topology.LogicalProcessorCount == GetActiveProcessorCount(ushort.MaxValue),
            "Logical processor count disagrees with Windows active count.");
        Require(topology.ProcessorGroupCount == GetActiveProcessorGroupCount(),
            "Processor group count disagrees with Windows active group count.");
        Console.WriteLine($"PASS [live Windows read-only] {topology.PackageCount} package(s), {topology.PhysicalCoreCount} cores, " +
            $"{topology.LogicalProcessorCount} logical processors, {topology.ProcessorGroupCount} group(s).");
    }

    private static CpuTopologyReading Read(WindowsTelemetryReader.QueryTopology query) =>
        WindowsTelemetryReader.ReadCpuTopology(query, CancellationToken.None);

    private static void AssertUnavailable(CpuTopologyReading result, CpuTopologyUnavailableReason reason, int? error = null) =>
        Require(result.Status == CpuTopologyStatus.Unavailable && result.Topology is null &&
            result.UnavailableReason == reason && result.Win32ErrorCode == error, $"Expected unavailable: {reason} ({error}).");

    private static async Task ExpectCancellationAsync(Func<Task> read, CancellationToken token)
    {
        try
        {
            await read().WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken == token)
        {
            return;
        }

        throw new InvalidOperationException("The topology read did not propagate cancellation.");
    }

    private static byte[] Processor(uint relationship, byte efficiencyClass, params (ushort Group, ulong Mask)[] affinities)
    {
        var bytes = Record(relationship, 32 + affinities.Length * 16);
        bytes[8] = relationship == Core && affinities is [{ Mask: > 0 } affinity] &&
            System.Numerics.BitOperations.PopCount(affinity.Mask) > 1 ? (byte)1 : (byte)0;
        bytes[9] = efficiencyClass;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(30), (ushort)affinities.Length);
        for (int i = 0; i < affinities.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(32 + 16 * i), affinities[i].Mask);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(40 + 16 * i), affinities[i].Group);
        }

        return bytes;
    }

    private static byte[] Record(uint relationship, int size)
    {
        var bytes = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, relationship);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)size);
        return bytes;
    }

    private static byte[] Join(params byte[][] records) => records.SelectMany(record => record).ToArray();

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetActiveProcessorCount(ushort groupNumber);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern ushort GetActiveProcessorGroupCount();
}
