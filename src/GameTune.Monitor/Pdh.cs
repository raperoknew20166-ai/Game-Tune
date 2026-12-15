using System.Runtime.InteropServices;

namespace GameTune.Monitor;

/// <summary>
/// Счётчики производительности Windows (те же, что в Диспетчере задач). Пути счётчиков английские —
/// PdhAddEnglishCounter работает на русской и украинской Windows без перевода имён.
/// </summary>
public sealed unsafe class PdhQuery : IDisposable
{
    private const uint FormatDouble = 0x00000200;
    private const uint FormatNoCap100 = 0x00008000;
    private const uint MoreData = 0x800007D2;

    private readonly IntPtr _query;
    private readonly Dictionary<string, IntPtr> _counters = [];
    private bool _disposed;

    public PdhQuery()
    {
        if (PdhOpenQueryW(null, IntPtr.Zero, out _query) != 0)
            throw new InvalidOperationException("PDH query could not be opened.");
    }

    /// <summary>Добавляет счётчик. false — такого счётчика нет на этом ПК.</summary>
    public bool Add(string path)
    {
        if (_counters.ContainsKey(path))
            return true;
        if (PdhAddEnglishCounterW(_query, path, IntPtr.Zero, out var counter) != 0)
            return false;
        _counters[path] = counter;
        return true;
    }

    public void Collect() => PdhCollectQueryData(_query);

    public double? Value(string path)
    {
        if (!_counters.TryGetValue(path, out var counter))
            return null;
        if (PdhGetFormattedCounterValue(counter, FormatDouble | FormatNoCap100, IntPtr.Zero, out var value) != 0 || value.Status > 1)
            return null;
        return value.Double;
    }

    /// <summary>Значения счётчика с «(*)» по экземплярам: имя экземпляра → значение.</summary>
    public IReadOnlyList<(string Instance, double Value)> Values(string path)
    {
        if (!_counters.TryGetValue(path, out var counter))
            return [];
        uint size = 0;
        var status = PdhGetFormattedCounterArrayW(counter, FormatDouble | FormatNoCap100, ref size, out _, IntPtr.Zero);
        if (status != MoreData || size == 0)
            return [];
        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArrayW(counter, FormatDouble | FormatNoCap100, ref size, out var count, buffer) != 0)
                return [];
            var items = (Item*)buffer;
            var result = new List<(string, double)>((int)count);
            for (var i = 0; i < count; i++)
                if (items[i].Value.Status <= 1)
                    result.Add((Marshal.PtrToStringUni(items[i].Name) ?? "", items[i].Value.Double));
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        PdhCloseQuery(_query);
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct FormattedValue
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public double Double;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Item
    {
        public IntPtr Name;
        public FormattedValue Value;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out FormattedValue value);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint size, out uint count, IntPtr items);
    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);
}
