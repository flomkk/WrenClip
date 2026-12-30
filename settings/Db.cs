// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;

namespace WrenClip.Settings;

/// <summary>The database is busy, damaged or not writable.</summary>
internal sealed class DbException(string message, int code) : IOException(message)
{
    public int Code { get; } = code;
}

/// <summary>
/// WrenClip's database (%APPDATA%\WrenClip\wrenclip.db), shared by UI and recorder. SQLite comes from
/// Windows (winsqlite3.dll). It is created, extended, backed up and repaired only in the recorder (src/util/DataStore.cpp),
/// the schema is there too. One connection per process, usable from any thread.
/// Use only simple statements: older Windows 10 lacks UPSERT and the JSON functions.
/// </summary>
internal static class Db
{
    private const int Schema = 3;  // at least this schema, see kVersion in src/util/DataStore.h
    private const int Row = 100, Done = 101, ReadWrite = 2, FullMutex = 0x10000;
    private static readonly IntPtr Transient = new(-1);
    private static readonly object Gate = new();
    private static IntPtr _db;
    private static DbException? _failed;  // last failure when opening
    private static long _failedAt;

    public static string FilePath => Core.DatabaseFile;

    /// <summary>One result row.</summary>
    internal readonly struct Record(IntPtr statement)
    {
        public string Text(int column) =>
            sqlite3_column_text(statement, column) is var p && p != IntPtr.Zero ? Marshal.PtrToStringUTF8(p, sqlite3_column_bytes(statement, column)) : "";
        public long Int(int column) => sqlite3_column_int64(statement, column);
        public bool Null(int column) => sqlite3_column_type(statement, column) == 5;
    }

    // ------------------------------------------------------------------ Connection

    /// <summary>Present, readable and already set up. Otherwise releases the file again so that the recorder can repair it.</summary>
    public static bool Ready()
    {
        try
        {
            if (File.Exists(FilePath) && Number("PRAGMA user_version") >= Schema) return true;
        }
        catch (DbException) { }
        Close();
        return false;
    }

    public static void Close()
    {
        lock (Gate)
        {
            if (_db != IntPtr.Zero) sqlite3_close_v2(_db);
            _db = IntPtr.Zero;
            _failed = null;
        }
    }

    private static IntPtr Open()
    {
        if (_db != IntPtr.Zero) return _db;
        // A locked file costs SQLite several attempts every time: not every call should wait for that
        if (_failed != null && Environment.TickCount64 - _failedAt < 2000) throw new DbException(_failed.Message, _failed.Code);
        int code = sqlite3_open_v2(FilePath, out IntPtr db, ReadWrite | FullMutex, IntPtr.Zero);
        if (code == 0)
        {
            sqlite3_busy_timeout(db, 5000);
            code = sqlite3_exec(db, "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON;", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        }
        if (code != 0)
        {
            _failed = Error(db, code);
            _failedAt = Environment.TickCount64;
            sqlite3_close_v2(db);
            throw _failed;
        }
        _failed = null;
        return _db = db;
    }

    private static DbException Error(IntPtr db, int code) =>
        new((Marshal.PtrToStringUTF8(db != IntPtr.Zero ? sqlite3_errmsg(db) : IntPtr.Zero) ?? "SQLite") + $" ({code})", code);

    // ------------------------------------------------------------------ Statements

    public static void Query(string sql, Action<Record> each, params object?[] values)
    {
        lock (Gate)
        {
            IntPtr db = Open();
            int code = sqlite3_prepare_v2(db, sql, -1, out IntPtr statement, IntPtr.Zero);
            if (code != 0) throw Error(db, code);
            try
            {
                for (int i = 0; i < values.Length; i++)
                {
                    code = values[i] switch
                    {
                        null => sqlite3_bind_null(statement, i + 1),
                        string s => Encoding.UTF8.GetBytes(s) is var bytes && bytes.Length > 0
                            ? sqlite3_bind_text(statement, i + 1, bytes, bytes.Length, Transient) : sqlite3_bind_text(statement, i + 1, new byte[1], 0, Transient),
                        bool b => sqlite3_bind_int64(statement, i + 1, b ? 1 : 0),
                        var number => sqlite3_bind_int64(statement, i + 1, Convert.ToInt64(number)),
                    };
                    if (code != 0) throw Error(db, code);
                }
                while ((code = sqlite3_step(statement)) == Row) each(new Record(statement));
                if (code != Done) throw Error(db, code);
            }
            finally
            {
                sqlite3_finalize(statement);
            }
        }
    }

    public static void Exec(string sql, params object?[] values) => Query(sql, _ => { }, values);

    public static long Number(string sql, params object?[] values)
    {
        long result = 0;
        bool first = true;
        Query(sql, r => { if (first) result = r.Int(0); first = false; }, values);
        return result;
    }

    /// <summary>
    /// All or nothing. durable: also survives a power failure right afterwards; without it only the state before is safe
    /// (for things that change every second, such as edit drafts).
    /// </summary>
    public static void Write(Action work, bool durable = true)
    {
        lock (Gate)
        {
            IntPtr db = Open();
            if (sqlite3_get_autocommit(db) == 0)  // already running inside one
            {
                work();
                return;
            }
            Exec(durable ? "PRAGMA synchronous=FULL" : "PRAGMA synchronous=NORMAL");
            Exec("BEGIN IMMEDIATE");
            try
            {
                work();
                Exec("COMMIT");
            }
            catch
            {
                sqlite3_exec(db, "ROLLBACK", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                throw;
            }
        }
    }

    // ------------------------------------------------------------------ Single values (table key_values, the value is JSON)

    public static string? Get(string key)
    {
        string? value = null;
        Query("SELECT value FROM key_values WHERE key = ?", r => value = r.Text(0), key);
        return value;
    }

    public static void Set(string key, string value, bool durable = true)
    {
        if (Get(key) == value) return;
        Write(() => Exec("INSERT OR REPLACE INTO key_values(key, value) VALUES(?, ?)", key, value), durable);
    }

    public static void Set(string key, JsonNode value) => Set(key, value.ToJsonString(Relaxed));

    public static void Remove(string key) => Exec("DELETE FROM key_values WHERE key = ?", key);

    /// <summary>An unreadable value is set aside instead of overwritten.</summary>
    public static void SetAside(string key)
    {
        string aside = $"{key}.damaged-{DateTime.Now:yyyyMMdd-HHmmss}";
        Exec("UPDATE OR REPLACE key_values SET key = ? WHERE key = ?", aside, key);
        DebugLog.Write("DATA", "Damaged value set aside: " + aside);
    }

    /// <summary>Keep umlauts readable.</summary>
    public static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // ------------------------------------------------------------------ Changes by the recorder

    private static DispatcherTimer? _watch;
    private static long _version;

    /// <summary>Someone else changed something (update check, autostart via the tray menu …). Arrives on the UI thread.</summary>
    public static event Action? Changed;

    /// <summary>Costs almost nothing: SQLite only compares a counter in shared memory.</summary>
    public static void StartWatching()
    {
        if (_watch != null) return;
        _version = Version();
        _watch = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _watch.Tick += (_, _) =>
        {
            long now = Version();
            _watch.Interval = TimeSpan.FromSeconds(now < 0 ? 15 : 1);
            if (now == _version || now < 0) return;
            _version = now;
            Changed?.Invoke();
        };
        _watch.Start();
    }

    /// <summary>While the window is hidden. A change in between is noticed right after resuming.</summary>
    public static void PauseWatching(bool on)
    {
        if (_watch != null) _watch.IsEnabled = !on;
    }

    /// <summary>Changes as soon as another process has written; -1 if the database is currently not reachable.</summary>
    public static long Version()
    {
        try { return Number("PRAGMA data_version"); }
        catch (DbException) { return -1; }
    }

    // ------------------------------------------------------------------ winsqlite3.dll

    private const string Dll = "winsqlite3.dll";

    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string file, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_close_v2(IntPtr db);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_busy_timeout(IntPtr db, int milliseconds);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr context, IntPtr error);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr sqlite3_errmsg(IntPtr db);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_get_autocommit(IntPtr db);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_prepare_v2(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int length, out IntPtr statement, IntPtr tail);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_step(IntPtr statement);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_finalize(IntPtr statement);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_bind_null(IntPtr statement, int index);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_bind_int64(IntPtr statement, int index, long value);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_bind_text(IntPtr statement, int index, byte[] value, int length, IntPtr destructor);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_column_type(IntPtr statement, int column);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern long sqlite3_column_int64(IntPtr statement, int column);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
    [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_column_bytes(IntPtr statement, int column);
}
