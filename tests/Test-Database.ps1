[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'database'
$source = Join-Path $testRoot 'DatabaseFixture.cs'
$binary = Join-Path $testRoot 'DatabaseFixture.exe'
@'
using System;
using System.Data;
using System.Data.Odbc;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using RelayDesk;

namespace RelayDesk
{
    internal static class AppLock
    {
        internal static bool Deny;
        internal static void EnsureAccess(string access) { if (Deny || access != "fixture-access") throw new InvalidOperationException("Synthetic database lock denial."); }
    }
}

internal static class DatabaseFixture
{
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_open_v2(byte[] path, out IntPtr database, int flags, IntPtr vfs);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_exec(IntPtr database, byte[] sql, IntPtr callback, IntPtr data, IntPtr error);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_close_v2(IntPtr database);
    private static DatabaseSettings settings;
    private static int assertions;
    private static void Check(bool condition, string message) { assertions++; if (!condition) throw new InvalidOperationException(message); }
    private static void Reject(Action action, string message)
    {
        bool rejected = false;
        try { action(); } catch (ArgumentException) { rejected = true; } catch (InvalidOperationException) { rejected = true; }
        Check(rejected, message);
    }
    private static DatabaseResult Execute(string sql, bool readOnly = true) { return DatabaseClient.Execute(settings, sql, readOnly, CancellationToken.None, "fixture-access"); }
    private static string Cell(DatabaseResult result, int row = 0, int column = 0) { return (string)result.Table.Rows[row][column]; }
    private static string OdbcValue(OdbcConnectionStringBuilder builder, string key)
    {
        string value = (string)builder[key];
        return value.StartsWith("{", StringComparison.Ordinal) && value.EndsWith("}", StringComparison.Ordinal)
            ? value.Substring(1, value.Length - 2).Replace("}}", "}") : value;
    }

    public static int Main(string[] args)
    {
        try
        {
            string path = Path.Combine(args[0], "synthetic.sqlite"); File.WriteAllBytes(path, new byte[0]);
            settings = new DatabaseSettings { Engine = "SQLite", Database = path };
            TestRoundtrip(); TestReadOnlyAndStatements(); TestLimits(); TestCancellation(); TestBusyTimeout(); TestConnections();
            Console.WriteLine("PASS: " + assertions + " database assertions; native SQLite on a synthetic file, no real database/ODBC connections.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static void TestRoundtrip()
    {
        Execute("CREATE TABLE fixture (id INTEGER PRIMARY KEY, name TEXT, optional TEXT, bytes BLOB)", false);
        var inserted = Execute("INSERT INTO fixture VALUES (1, 'caf\u00e9 \uD83D\uDE92', NULL, X'0001'), (2, 'O''Brien; safe', 'value', NULL)", false);
        Check(inserted.Affected == 2, "SQLite did not report inserted row count.");
        DatabaseResult result = Execute("SELECT name, optional, bytes, name AS name FROM fixture ORDER BY id");
        Check(result.Table.Rows.Count == 2 && result.Table.Columns.Count == 4 && Cell(result) == "caf\u00e9 \uD83D\uDE92", "SQLite did not round-trip Unicode values.");
        Check(Cell(result, 0, 1) == "NULL" && Cell(result, 0, 2) == "[binary value]" && Cell(result, 1, 0) == "O'Brien; safe", "SQLite NULL/blob/quoted string rendering changed.");
        Check(result.Table.Columns[0].ColumnName != result.Table.Columns[3].ColumnName, "Duplicate result column names collided.");
        Check(Execute(DatabaseClient.SchemaSql("SQLite")).Table.Rows.Cast<DataRow>().Any(row => (string)row[0] == "fixture"), "Schema browsing omitted the synthetic table.");
        Check(Cell(Execute("SELECT 'one;''two' AS \"semi;colon\";")) == "one;'two", "Quoted semicolons or doubled apostrophes were treated as statement boundaries.");
    }

    private static void TestReadOnlyAndStatements()
    {
        byte[] before = File.ReadAllBytes(settings.Database);
        foreach (string sql in new[] { "INSERT INTO fixture(id) VALUES (3)", "UPDATE fixture SET name='changed'", "DELETE FROM fixture", "DROP TABLE fixture", "WITH changed AS (DELETE FROM fixture RETURNING id) SELECT id FROM changed", "SELECT name INTO another FROM fixture" })
            Reject(() => Execute(sql), "Read-only mode accepted a data/schema change: " + sql);
        foreach (string sql in new[] { "SELECT 1; DROP TABLE fixture", "SELECT 1;\nSELECT 2", "SELECT 1 -- hidden", "SELECT 1 /* hidden */", "SELECT 1 # hidden", "SELECT $tag$escape$tag$", "SELECT E'one\\'; DROP TABLE fixture", "SELECT 'unterminated", "ATTACH DATABASE 'other' AS other", "PRAGMA writable_schema=1", "BEGIN" })
            Reject(() => Execute(sql, false), "Unsafe statement boundary/session command was accepted: " + sql);
        Reject(() => Execute(" "), "Empty SQL was accepted.");
        Check(File.ReadAllBytes(settings.Database).SequenceEqual(before) && Cell(Execute("SELECT count(*) FROM fixture")) == "2", "Rejected or read-only statements changed the database.");
        Reject(() => SqliteDatabase.Execute(settings.Database, "DELETE FROM fixture", true, CancellationToken.None, "fixture-access"), "Native SQLite read-only enforcement accepted a direct mutation.");
        AppLock.Deny = true;
        Reject(() => Execute("INSERT INTO fixture(id) VALUES (4)", false), "A locked operation reached SQLite.");
        AppLock.Deny = false;
        Check(Cell(Execute("SELECT count(*) FROM fixture")) == "2", "A locked or rejected native operation changed data.");
    }

    private static void TestLimits()
    {
        DatabaseResult rows = Execute("WITH RECURSIVE sequence(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM sequence WHERE n<1500) SELECT n FROM sequence");
        Check(rows.Table.Rows.Count == DatabaseClient.RowLimit && rows.Truncated, "SQLite rows exceeded the display limit or lacked truncation notice.");
        DatabaseResult text = Execute("SELECT '" + new string('a', 5000) + "'");
        Check(Cell(text).StartsWith(new string('a', 100), StringComparison.Ordinal) && Cell(text).EndsWith(" [truncated]", StringComparison.Ordinal) && Cell(text).Length < 5000, "A long cell was not bounded and marked.");
        string unicode = Cell(Execute("SELECT '" + new string('\u20ac', 5000) + "'"));
        Check(unicode.IndexOf('\ufffd') < 0 && unicode.EndsWith(" [truncated]", StringComparison.Ordinal), "Cell truncation split a UTF-8 sequence and corrupted Unicode.");
        string wide = "SELECT " + String.Join(",", Enumerable.Range(0, DatabaseClient.ColumnLimit + 1).Select(i => i + " AS c" + i));
        Reject(() => Execute(wide), "SQLite accepted more than the configured column limit.");
        string large = new string('x', 3000);
        DatabaseResult bounded = Execute("WITH RECURSIVE sequence(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM sequence WHERE n<1000) SELECT '" + large + "','" + large + "' FROM sequence");
        Check(bounded.Truncated && bounded.Table.Rows.Count < DatabaseClient.RowLimit && bounded.Characters <= DatabaseClient.ResultLimit,
            "The aggregate result budget was not enforced before the row cap.");
    }

    private static void TestCancellation()
    {
        const string expensive = "WITH RECURSIVE sequence(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM sequence WHERE n<1000000000) SELECT sum(n) FROM sequence";
        using (var cancel = new CancellationTokenSource())
        {
            cancel.Cancel(); bool canceled = false;
            try { DatabaseClient.Execute(settings, "SELECT 1", true, cancel.Token, "fixture-access"); } catch (OperationCanceledException) { canceled = true; }
            Check(canceled, "A pre-canceled query was executed.");
        }
        using (var cancel = new CancellationTokenSource())
        {
            cancel.CancelAfter(60); bool canceled = false; var timer = Stopwatch.StartNew();
            try { DatabaseClient.Execute(settings, expensive, true, cancel.Token, "fixture-access"); } catch (OperationCanceledException) { canceled = true; }
            Check(canceled && timer.ElapsedMilliseconds < 5000, "A running recursive SQLite query did not cancel promptly.");
        }
        using (var cancel = new CancellationTokenSource())
        {
            cancel.CancelAfter(60); bool canceled = false;
            string insert = "WITH RECURSIVE sequence(n) AS (SELECT 10 UNION ALL SELECT n+1 FROM sequence WHERE n<1000000000) INSERT INTO fixture(id,name) SELECT n,'cancel fixture' FROM sequence";
            try { DatabaseClient.Execute(settings, insert, false, cancel.Token, "fixture-access"); } catch (OperationCanceledException) { canceled = true; }
            Check(canceled && Cell(Execute("SELECT count(*) FROM fixture")) == "2", "Canceling a write left a partially applied SQLite statement.");
        }
    }

    private static void TestBusyTimeout()
    {
        IntPtr holder = IntPtr.Zero;
        try
        {
            Check(sqlite3_open_v2(Encoding.UTF8.GetBytes(settings.Database + "\0"), out holder, 2 | 0x10000, IntPtr.Zero) == 0, "Synthetic lock holder could not open SQLite.");
            Check(sqlite3_exec(holder, Encoding.UTF8.GetBytes("BEGIN EXCLUSIVE\0"), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) == 0, "Synthetic SQLite lock could not be acquired.");
            var timer = Stopwatch.StartNew(); Reject(() => Execute("SELECT name FROM fixture"), "SQLite ignored an exclusive database lock.");
            Check(timer.ElapsedMilliseconds < 5000, "A locked database exceeded the bounded busy timeout.");
        }
        finally { if (holder != IntPtr.Zero) { sqlite3_exec(holder, Encoding.UTF8.GetBytes("ROLLBACK\0"), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero); sqlite3_close_v2(holder); } }
        Check(Cell(Execute("SELECT count(*) FROM fixture")) == "2", "Busy timeout changed the synthetic data.");
    }

    private static void TestConnections()
    {
        foreach (string engine in new[] { "PostgreSQL", "MySQL" })
        {
            var value = new DatabaseSettings { Engine = engine, Driver = engine + " fixture Unicode", Host = "fixture;SSLMODE=DISABLED", Database = "fixture;UID=injected", User = "fixture;PWD=injected", Password = "secret};SSLMODE=DISABLED;UID=other", Port = engine == "PostgreSQL" ? 5432 : 3306, Certificate = "C:\\fixture's\\ca.pem" };
            var parsed = new OdbcConnectionStringBuilder(value.BuildConnectionString(true));
            Check(OdbcValue(parsed, engine == "PostgreSQL" ? "Servername" : "SERVER") == value.Host && OdbcValue(parsed, "DATABASE") == value.Database && OdbcValue(parsed, "UID") == value.User && OdbcValue(parsed, "PWD") == value.Password, "ODBC values escaped their fields or lost credential characters.");
            Check((string)parsed["SSLMODE"] == (engine == "PostgreSQL" ? "verify-full" : "VERIFY_IDENTITY"), "Connection string injection weakened TLS identity validation.");
            if (engine == "PostgreSQL")
            {
                Check((string)parsed["ReadOnly"] == "1" && (string)parsed["UseDeclareFetch"] == "1", "PostgreSQL connection omitted read-only/bounded fetch settings.");
                var writable = new OdbcConnectionStringBuilder(value.BuildConnectionString(false)); Check((string)writable["ReadOnly"] == "0", "PostgreSQL Allow changes did not alter its connection setting.");
                Check(((string)parsed["Pqopt"]).StartsWith("sslrootcert='", StringComparison.Ordinal) && !parsed.ContainsKey("injected"), "PostgreSQL CA settings introduced connection keys.");
            }
            else Check((string)parsed["MULTI_STATEMENTS"] == "0" && (string)parsed["NO_CACHE"] == "1" && (string)parsed["SSLCA"] == value.Certificate, "MySQL connection omitted bounded single-statement/TLS CA settings.");
        }
    }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
& (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe') /nologo /target:exe /platform:x64 /langversion:5 /warnaserror+ /r:System.Data.dll "/out:$binary" (Join-Path $project 'src\DatabaseClient.cs') $source
if ($LASTEXITCODE -ne 0) { throw 'Database fixture compilation failed.' }
& $binary $testRoot
if ($LASTEXITCODE -ne 0) { throw "Database checks failed. Isolated fixtures retained at $testRoot" }
Write-Output "Isolated database fixtures retained at $testRoot"
