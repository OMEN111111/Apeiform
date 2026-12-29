using System.Reflection;
using System.Runtime.InteropServices;
using Apeiform.Contracts;

namespace Apeiform.Storage;

internal sealed class SqliteDatabase : IDisposable
{
    private const int Row = 100;
    private const int Done = 101;
    private const int ReadWrite = 0x00000002;
    private const int Create = 0x00000004;
    private const int FullMutex = 0x00010000;
    private const int NoFollow = 0x01000000;
    private nint handle;

    internal SqliteDatabase(string path, bool create)
    {
        int version;
        try
        {
            version = Native.sqlite3_libversion_number();
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            throw new ProjectException("sqlite_unavailable", "A compatible SQLite runtime could not be loaded.");
        }

        // SQLite documents the fix in 3.51.3 and the backport lines 3.44.6 and 3.50.7.
        if (version < 3_051_003 &&
            version is not (>= 3_050_007 and < 3_051_000) &&
            version is not (>= 3_044_006 and < 3_045_000))
        {
            throw new ProjectException("sqlite_unavailable", "The SQLite runtime is missing the required WAL recovery fix.");
        }

        try
        {
            Check(Native.sqlite3_open_v2(path, out handle, ReadWrite | FullMutex | NoFollow | (create ? Create : 0), 0));
            Check(Native.sqlite3_busy_timeout(handle, 900));
            Execute("PRAGMA foreign_keys=ON; PRAGMA trusted_schema=OFF");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal void EnableDurableWal()
    {
        if (Query("PRAGMA journal_mode=WAL", row => row.Text(0)).SingleOrDefault() != "wal")
            throw new ProjectException("wal_unavailable", "This project location does not support SQLite WAL mode.");
        Execute("PRAGMA synchronous=FULL");
    }

    internal void Execute(string sql)
    {
        Check(Native.sqlite3_exec(handle, sql, 0, 0, 0));
    }

    internal void Execute(string sql, params object?[] values)
    {
        using var statement = Prepare(sql, values);
        Check(Native.sqlite3_step(statement.Handle), Done);
    }

    internal int ExecuteChanges(string sql, params object?[] values)
    {
        using var statement = Prepare(sql, values);
        Check(Native.sqlite3_step(statement.Handle), Done);
        return Native.sqlite3_changes(handle);
    }

    internal List<T> Query<T>(string sql, Func<Statement, T> read, params object?[] values)
    {
        using var statement = Prepare(sql, values);
        var results = new List<T>();
        int code;
        while ((code = Native.sqlite3_step(statement.Handle)) == Row)
            results.Add(read(statement));
        Check(code, Done);
        return results;
    }

    internal void Transaction(Action action)
    {
        Execute("BEGIN IMMEDIATE");
        try
        {
            action();
            Execute("COMMIT");
        }
        catch
        {
            if (Native.sqlite3_get_autocommit(handle) == 0)
                Native.sqlite3_exec(handle, "ROLLBACK", 0, 0, 0);
            throw;
        }
    }

    private Statement Prepare(string sql, object?[] values)
    {
        var code = Native.sqlite3_prepare_v2(handle, sql, -1, out var statementHandle, 0);
        var statement = new Statement(statementHandle);
        try
        {
            Check(code);
            for (var i = 0; i < values.Length; i++)
            {
                code = values[i] switch
                {
                    null => Native.sqlite3_bind_null(statementHandle, i + 1),
                    string text => Native.sqlite3_bind_text(statementHandle, i + 1, text, -1, -1),
                    int number => Native.sqlite3_bind_int64(statementHandle, i + 1, number),
                    long number => Native.sqlite3_bind_int64(statementHandle, i + 1, number),
                    double number => Native.sqlite3_bind_double(statementHandle, i + 1, number),
                    _ => throw new ArgumentException("Unsupported SQLite parameter type.")
                };
                Check(code);
            }
            return statement;
        }
        catch
        {
            statement.Dispose();
            throw;
        }
    }

    private static void Check(int code, int expected = 0)
    {
        if (code == expected)
            return;
        throw (code & 0xff) switch
        {
            5 or 6 => new ProjectException("project_busy", "The project database is busy. Try again shortly.", true),
            8 or 10 or 13 or 14 => new ProjectException("storage_io", "The project database could not be read or written. Check location, space and access.", true),
            11 or 26 => new ProjectException("project_corrupt", "The project database is damaged or has an invalid format."),
            _ => new ProjectException("storage_error", $"The project database operation failed (SQLite {code}).")
        };
    }

    public void Dispose()
    {
        if (handle != 0)
        {
            Native.sqlite3_close_v2(handle);
            handle = 0;
        }
    }

    internal sealed class Statement(nint handle) : IDisposable
    {
        internal nint Handle { get; } = handle;
        private Dictionary<string, int>? _ordinals;

        /// <summary>Resolves a column ordinal by name (case-insensitive) once per statement, so readers are bound to
        /// column names instead of brittle positional indexes.</summary>
        internal int Ordinal(string column)
        {
            _ordinals ??= BuildOrdinals();
            return _ordinals.TryGetValue(column, out int ordinal)
                ? ordinal
                : throw new ProjectException("project_corrupt", $"The project database result set has no column '{column}'.");
        }

        private Dictionary<string, int> BuildOrdinals()
        {
            int count = Native.sqlite3_column_count(Handle);
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < count; i++)
            {
                string? name = Marshal.PtrToStringUTF8(Native.sqlite3_column_name(Handle, i));
                if (!string.IsNullOrEmpty(name))
                    map[name] = i;
            }
            return map;
        }

        internal string? TextOrNull(int ordinal) => Marshal.PtrToStringUTF8(Native.sqlite3_column_text(Handle, ordinal));

        internal string Text(int ordinal) => TextOrNull(ordinal)
            ?? throw new ProjectException("project_corrupt", "The project database has an unexpected empty field.");

        internal long Integer(int ordinal) => Native.sqlite3_column_int64(Handle, ordinal);

        internal long? IntegerOrNull(int ordinal) => Native.sqlite3_column_type(Handle, ordinal) == 5 ? null : Native.sqlite3_column_int64(Handle, ordinal);

        internal double Real(int ordinal) => Native.sqlite3_column_double(Handle, ordinal);

        internal double? RealOrNull(int ordinal) => Native.sqlite3_column_type(Handle, ordinal) == 5 ? null : Native.sqlite3_column_double(Handle, ordinal);

        internal string? TextOrNull(string column) => TextOrNull(Ordinal(column));

        internal string Text(string column) => Text(Ordinal(column));

        internal long Integer(string column) => Integer(Ordinal(column));

        internal long? IntegerOrNull(string column) => IntegerOrNull(Ordinal(column));

        internal double Real(string column) => Real(Ordinal(column));

        internal double? RealOrNull(string column) => RealOrNull(Ordinal(column));

        public void Dispose()
        {
            if (Handle != 0)
                Native.sqlite3_finalize(Handle);
        }
    }

    private static class Native
    {
        private const string Library = "apeiform-sqlite";

        static Native()
        {
            NativeLibrary.SetDllImportResolver(typeof(SqliteDatabase).Assembly, Resolve);
        }

        private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
        {
            if (name != Library)
                return 0;
            if (OperatingSystem.IsWindows())
            {
                var bundledPath = Path.Combine(AppContext.BaseDirectory, "sqlite3.dll");
                if (File.Exists(bundledPath))
                    return NativeLibrary.Load(bundledPath);
                return NativeLibrary.Load("winsqlite3.dll", assembly, DllImportSearchPath.System32);
            }
            if (OperatingSystem.IsMacOS())
                return NativeLibrary.Load("/usr/lib/libsqlite3.dylib");
            return NativeLibrary.Load("libsqlite3.so.0");
        }

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_libversion_number();

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out nint db, int flags, nint vfs);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_busy_timeout(nint db, int ms);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_exec(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, nint callback, nint context, nint error);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_prepare_v2(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int length, out nint statement, nint tail);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_bind_null(nint statement, int index);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_bind_int64(nint statement, int index, long value);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_bind_double(nint statement, int index, double value);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_bind_text(nint statement, int index, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int length, nint destructor);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_step(nint statement);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern nint sqlite3_column_text(nint statement, int index);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_column_count(nint statement);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern nint sqlite3_column_name(nint statement, int index);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_column_type(nint statement, int index);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern long sqlite3_column_int64(nint statement, int index);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern double sqlite3_column_double(nint statement, int index);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_get_autocommit(nint db);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_changes(nint db);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_finalize(nint statement);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_close_v2(nint db);
    }
}
