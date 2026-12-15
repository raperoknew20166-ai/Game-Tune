using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace GameTune.Storage;

internal static class Sqlite
{
    private const string Library = "winsqlite3.dll";
    private const int Ok = 0;
    private const int Row = 100;
    private const int Done = 101;
    private const int OpenReadWrite = 0x2;
    private const int OpenCreate = 0x4;
    private const int OpenPrivateCache = 0x40000;
    private const int BusyTimeoutMs = 5_000;
    private static readonly IntPtr Transient = new(-1);

    internal static Connection Open(string path, bool create)
    {
        var flags = OpenReadWrite | OpenPrivateCache | (create ? OpenCreate : 0);
        var result = sqlite3_open_v2(path, out var connection, flags, IntPtr.Zero);
        try
        {
            Check(result, "open");
            Check(sqlite3_busy_timeout(connection, BusyTimeoutMs), "set busy timeout");
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void Check(int result, string operation)
    {
        if (result != Ok)
            throw new IOException($"SQLite could not {operation} (result {result}).");
    }

    internal sealed class Connection : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Connection() : base(ownsHandle: true) { }

        internal Statement Prepare(string sql)
        {
            var result = sqlite3_prepare_v2(this, sql, -1, out var statement, IntPtr.Zero);
            if (result != Ok)
            {
                statement.Dispose();
                Check(result, "prepare statement");
            }

            return statement;
        }

        internal void Execute(string sql)
        {
            using var statement = Prepare(sql);
            statement.Execute();
        }

        protected override bool ReleaseHandle() => sqlite3_close_v2(handle) == Ok;
    }

    internal sealed class Statement : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Statement() : base(ownsHandle: true) { }

        internal void BindInt64(int index, long value) => Check(sqlite3_bind_int64(this, index, value), "bind value");

        internal void BindText(int index, string value) =>
            Check(sqlite3_bind_text(this, index, value, -1, Transient), "bind value");

        internal long GetInt64(int column) => sqlite3_column_int64(this, column);

        internal string GetText(int column) => Marshal.PtrToStringUTF8(sqlite3_column_text(this, column))
            ?? throw new InvalidDataException("SQLite returned an unexpected null text value.");

        internal bool Read() => sqlite3_step(this) switch
        {
            Row => true,
            Done => false,
            var result => throw new IOException($"SQLite could not step statement (result {result}).")
        };

        internal void Execute()
        {
            if (Read())
                throw new InvalidOperationException("SQLite command unexpectedly returned a row.");
        }

        protected override bool ReleaseHandle()
        {
            // Finalize always releases the statement; its result can repeat a previous step error.
            _ = sqlite3_finalize(handle);
            return true;
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string filename,
        out Connection connection, int flags, IntPtr vfs);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_close_v2(IntPtr connection);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_busy_timeout(Connection connection, int milliseconds);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_prepare_v2(Connection connection, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
        int byteCount, out Statement statement, IntPtr tail);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_bind_int64(Statement statement, int index, long value);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_bind_text(Statement statement, int index,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int byteCount, IntPtr destructor);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_step(Statement statement);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern long sqlite3_column_int64(Statement statement, int column);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr sqlite3_column_text(Statement statement, int column);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_finalize(IntPtr statement);
}
