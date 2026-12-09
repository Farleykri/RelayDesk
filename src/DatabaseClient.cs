using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Odbc;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace RelayDesk
{
    internal sealed class DatabaseSettings
    {
        internal string Engine = "SQLite", Driver = "", Host = "", Database = "", User = "", Password = "", Certificate = "";
        internal int Port = 5432;

        internal static string[] Drivers(string engine)
        {
            using (RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (RegistryKey drivers = root.OpenSubKey(@"SOFTWARE\ODBC\ODBCINST.INI\ODBC Drivers"))
                return drivers == null ? new string[0] : drivers.GetValueNames().Where(name =>
                    (engine == "PostgreSQL" ? name.StartsWith("PostgreSQL", StringComparison.OrdinalIgnoreCase) :
                    engine == "MySQL" && Regex.IsMatch(name, @"\AMySQL ODBC (?:[89]|[1-9][0-9]+)\.", RegexOptions.IgnoreCase)) &&
                    name.IndexOf("Unicode", StringComparison.OrdinalIgnoreCase) >= 0).OrderByDescending(name => name).ToArray();
        }

        internal string ConnectionString(bool readOnly)
        {
            if (Engine != "PostgreSQL" && Engine != "MySQL") throw new ArgumentException("Choose PostgreSQL or MySQL.");
            if (!Drivers(Engine).Contains(Driver)) throw new InvalidOperationException("Install a 64-bit " + Engine + " Unicode ODBC driver (MySQL 8 or newer), then reopen this window.");
            if (String.IsNullOrWhiteSpace(Host) || Host.Any(Char.IsControl) || Port < 1 || Port > 65535 || String.IsNullOrWhiteSpace(Database) || String.IsNullOrWhiteSpace(User))
                throw new ArgumentException("Enter a host, port, database and username.");
            if (!String.IsNullOrWhiteSpace(Certificate) && !File.Exists(Certificate)) throw new ArgumentException("The CA certificate file does not exist.");
            return BuildConnectionString(readOnly);
        }

        internal string BuildConnectionString(bool readOnly)
        {
            var builder = new OdbcConnectionStringBuilder(); builder.Driver = Driver;
            builder[Engine == "PostgreSQL" ? "Servername" : "SERVER"] = Host;
            builder["PORT"] = Port; builder["DATABASE"] = Database; builder["UID"] = User; builder["PWD"] = Password;
            if (Engine == "PostgreSQL")
            {
                builder["SSLmode"] = "verify-full"; builder["ReadOnly"] = readOnly ? "1" : "0";
                builder["UseDeclareFetch"] = "1"; builder["Fetch"] = "100";
                if (!String.IsNullOrWhiteSpace(Certificate)) builder["Pqopt"] = "sslrootcert='" + Certificate.Replace("\\", "\\\\").Replace("'", "\\'") + "'";
            }
            else
            {
                builder["SSLMODE"] = "VERIFY_IDENTITY"; builder["MULTI_STATEMENTS"] = "0"; builder["NO_CACHE"] = "1";
                if (!String.IsNullOrWhiteSpace(Certificate)) builder["SSLCA"] = Certificate;
            }
            return builder.ConnectionString;
        }
    }

    internal sealed class DatabaseResult
    {
        internal readonly DataTable Table = new DataTable();
        internal bool Truncated;
        internal int Affected;
        internal int Characters;
    }

    internal static class DatabaseClient
    {
        internal const int RowLimit = 1000, CellLimit = 4096, ColumnLimit = 128;
        internal const int ResultLimit = 4 * 1024 * 1024;

        internal static string ValidateSql(string sql, bool readOnly)
        {
            sql = (sql ?? "").Trim();
            if (sql.Length == 0 || sql.Length > 65536) throw new ArgumentException("Enter one SQL statement, up to 64 KiB.");
            // A conservative common SQL subset keeps statement boundaries independent of driver modes.
            if (sql.IndexOf('\\') >= 0 || sql.IndexOf('\0') >= 0 || sql.Contains("/*") || sql.Contains("--") || sql.Contains("#") || sql.Contains("$"))
                throw new ArgumentException("Use a single statement without comments, dollar quotes or backslash escapes. Double apostrophes inside strings.");
            var words = new StringBuilder(); char quote = '\0'; bool ended = false;
            for (int i = 0; i < sql.Length; i++)
            {
                char c = sql[i];
                if (quote != '\0')
                {
                    if (c == quote) { if (i + 1 < sql.Length && sql[i + 1] == quote) i++; else quote = '\0'; }
                    continue;
                }
                if (ended && !Char.IsWhiteSpace(c)) throw new ArgumentException("Run one SQL statement at a time.");
                if (c == '\'' || c == '"' || c == '`') { quote = c; words.Append(' '); }
                else if (c == ';') { ended = true; words.Append(' '); }
                else words.Append(c);
            }
            if (quote != '\0') throw new ArgumentException("Close all quoted strings and identifiers.");
            string tokens = words.ToString().Trim().ToUpperInvariant();
            if (!Regex.IsMatch(tokens, @"\A(SELECT|WITH|EXPLAIN|SHOW|DESCRIBE|INSERT|UPDATE|DELETE|REPLACE|CREATE|ALTER|DROP|TRUNCATE|VACUUM|ANALYZE)\b"))
                throw new ArgumentException("Use a query or data/schema statement. Transaction control, ATTACH, PRAGMA and session commands are not supported.");
            if (readOnly && (!Regex.IsMatch(tokens, @"\A(SELECT|WITH|EXPLAIN|SHOW|DESCRIBE)\b") ||
                Regex.IsMatch(tokens, @"\b(INSERT|UPDATE|DELETE|REPLACE|CREATE|ALTER|DROP|TRUNCATE|VACUUM|ANALYZE|INTO|OUTFILE|DUMPFILE|LOAD|CALL|DO)\b")))
                throw new InvalidOperationException("This statement requires Allow changes and a confirmation.");
            return sql.TrimEnd().TrimEnd(';').TrimEnd();
        }

        internal static string SchemaSql(string engine)
        {
            return engine == "SQLite" ? "SELECT name, type, sql FROM sqlite_master WHERE type IN ('table','view') ORDER BY name" :
                engine == "PostgreSQL" ? "SELECT table_schema, table_name, table_type FROM information_schema.tables WHERE table_schema NOT IN ('pg_catalog','information_schema') ORDER BY table_schema, table_name" :
                "SELECT table_schema, table_name, table_type FROM information_schema.tables WHERE table_schema = DATABASE() ORDER BY table_name";
        }

        internal static DatabaseResult Execute(DatabaseSettings settings, string sql, bool readOnly, CancellationToken cancellation, string access)
        {
            sql = ValidateSql(sql, readOnly); cancellation.ThrowIfCancellationRequested(); AppLock.EnsureAccess(access);
            if (settings.Engine == "SQLite") return SqliteDatabase.Execute(settings.Database, sql, readOnly, cancellation, access);
            using (var connection = new OdbcConnection(settings.ConnectionString(readOnly)))
            {
                connection.ConnectionTimeout = 15;
                connection.Open(); cancellation.ThrowIfCancellationRequested(); AppLock.EnsureAccess(access);
                if (settings.Engine == "MySQL" && readOnly)
                    ExecuteControl(connection, null, "SET SESSION TRANSACTION READ ONLY", cancellation);
                using (OdbcTransaction transaction = connection.BeginTransaction())
                {
                    if (settings.Engine == "PostgreSQL" && readOnly) ExecuteControl(connection, transaction, "SET TRANSACTION READ ONLY", cancellation);
                    using (var command = new OdbcCommand(sql, connection, transaction) { CommandTimeout = 30 })
                    using (cancellation.Register(() => QueueCancel(command)))
                    {
                        AppLock.EnsureAccess(access); cancellation.ThrowIfCancellationRequested();
                        var result = new DatabaseResult();
                        using (OdbcDataReader reader = command.ExecuteReader(CommandBehavior.SingleResult | CommandBehavior.SequentialAccess))
                        {
                            if (reader.FieldCount > ColumnLimit) throw new InvalidOperationException("Select at most 128 columns.");
                            for (int i = 0; i < reader.FieldCount; i++) AddColumn(result.Table, reader.GetName(i), i);
                            while (reader.Read())
                            {
                                cancellation.ThrowIfCancellationRequested(); AppLock.EnsureAccess(access);
                                if (result.Table.Rows.Count == RowLimit) { result.Truncated = true; break; }
                                var row = new object[reader.FieldCount];
                                for (int i = 0; i < row.Length; i++) row[i] = ReadCell(reader, i);
                                if (!AddRow(result, row)) break;
                            }
                            result.Affected = reader.RecordsAffected;
                        }
                        cancellation.ThrowIfCancellationRequested(); AppLock.EnsureAccess(access);
                        if (readOnly) transaction.Rollback(); else transaction.Commit();
                        return result;
                    }
                }
            }
        }

        private static void ExecuteControl(OdbcConnection connection, OdbcTransaction transaction, string text, CancellationToken cancellation)
        {
            using (var command = new OdbcCommand(text, connection, transaction) { CommandTimeout = 30 })
            using (cancellation.Register(() => QueueCancel(command)))
            { cancellation.ThrowIfCancellationRequested(); command.ExecuteNonQuery(); }
        }

        private static void QueueCancel(OdbcCommand command)
        {
            ThreadPool.QueueUserWorkItem(unused => { try { command.Cancel(); } catch (Exception) { } });
        }

        private static object ReadCell(OdbcDataReader reader, int index)
        {
            if (reader.IsDBNull(index)) return "NULL";
            Type type = reader.GetFieldType(index);
            if (type == typeof(byte[])) return "[binary value]";
            if (type == typeof(string))
            {
                var buffer = new char[CellLimit + 1]; long length = reader.GetChars(index, 0, buffer, 0, buffer.Length);
                return new string(buffer, 0, (int)Math.Min(length, CellLimit)) + (length > CellLimit ? " [truncated]" : "");
            }
            string value = Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture);
            return value.Length > CellLimit ? value.Substring(0, CellLimit) + " [truncated]" : value;
        }

        internal static void AddColumn(DataTable table, string name, int index)
        {
            name = String.IsNullOrEmpty(name) ? "Column " + (index + 1) : name;
            string unique = name; int suffix = 2;
            while (table.Columns.Contains(unique)) unique = name + " (" + suffix++ + ")";
            table.Columns.Add(unique, typeof(string));
        }

        internal static bool AddRow(DatabaseResult result, object[] row)
        {
            int size = row.Sum(value => ((string)value).Length);
            if (size > ResultLimit - result.Characters) { result.Truncated = true; return false; }
            result.Characters += size; result.Table.Rows.Add(row); return true;
        }
    }

    internal static class SqliteDatabase
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Progress(IntPtr data);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_open_v2(byte[] path, out IntPtr db, int flags, IntPtr vfs);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_close_v2(IntPtr db);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int length, out IntPtr statement, IntPtr tail);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_step(IntPtr statement);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_finalize(IntPtr statement);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_stmt_readonly(IntPtr statement);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_count(IntPtr statement);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_column_name(IntPtr statement, int index);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_column_text(IntPtr statement, int index);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_bytes(IntPtr statement, int index);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_type(IntPtr statement, int index);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_changes(IntPtr db);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_errmsg(IntPtr db);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_busy_timeout(IntPtr db, int milliseconds);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_limit(IntPtr db, int id, int value);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern void sqlite3_progress_handler(IntPtr db, int instructions, Progress callback, IntPtr data);

        internal static DatabaseResult Execute(string path, string sql, bool readOnly, CancellationToken cancellation, string access)
        {
            path = Path.GetFullPath(path);
            if (!File.Exists(path)) throw new ArgumentException("Choose an existing SQLite database file.");
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("Choose the database file directly, not a link.");
            IntPtr db = IntPtr.Zero, statement = IntPtr.Zero;
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            Progress progress = unused => { try { AppLock.EnsureAccess(access); return cancellation.IsCancellationRequested || DateTime.UtcNow > deadline ? 1 : 0; } catch (Exception) { return 1; } };
            try
            {
                int opened = sqlite3_open_v2(Utf8(path), out db, (readOnly ? 1 : 2) | 0x10000, IntPtr.Zero);
                if (opened != 0) throw new InvalidOperationException(db == IntPtr.Zero ? "SQLite could not open the file." : Error(db));
                sqlite3_busy_timeout(db, 1000); sqlite3_limit(db, 0, 8 * 1024 * 1024); sqlite3_limit(db, 2, DatabaseClient.ColumnLimit);
                sqlite3_progress_handler(db, 1000, progress, IntPtr.Zero);
                byte[] bytes = Utf8(sql);
                if (sqlite3_prepare_v2(db, bytes, bytes.Length, out statement, IntPtr.Zero) != 0) throw new InvalidOperationException(Error(db));
                if (statement == IntPtr.Zero) throw new ArgumentException("Enter a SQL statement.");
                if (readOnly && sqlite3_stmt_readonly(statement) == 0) throw new InvalidOperationException("This statement changes the database. Enable Allow changes first.");
                var result = new DatabaseResult(); int columns = sqlite3_column_count(statement);
                for (int i = 0; i < columns; i++) DatabaseClient.AddColumn(result.Table, Text(sqlite3_column_name(statement, i), 256), i);
                while (true)
                {
                    cancellation.ThrowIfCancellationRequested(); AppLock.EnsureAccess(access);
                    int status = sqlite3_step(statement);
                    if (status == 101) break;
                    if (status != 100) { cancellation.ThrowIfCancellationRequested(); throw new InvalidOperationException(Error(db)); }
                    if (result.Table.Rows.Count == DatabaseClient.RowLimit) { result.Truncated = true; break; }
                    var row = new object[columns];
                    for (int i = 0; i < columns; i++)
                    {
                        int type = sqlite3_column_type(statement, i);
                        if (type == 5) row[i] = "NULL";
                        else if (type == 4) row[i] = "[binary value]";
                        else
                        {
                            IntPtr text = sqlite3_column_text(statement, i); int size = sqlite3_column_bytes(statement, i);
                            row[i] = Text(text, Math.Min(size, DatabaseClient.CellLimit), size > DatabaseClient.CellLimit) + (size > DatabaseClient.CellLimit ? " [truncated]" : "");
                        }
                    }
                    if (!DatabaseClient.AddRow(result, row)) break;
                }
                result.Affected = sqlite3_changes(db); return result;
            }
            finally
            {
                if (statement != IntPtr.Zero) sqlite3_finalize(statement);
                if (db != IntPtr.Zero) { sqlite3_progress_handler(db, 0, null, IntPtr.Zero); sqlite3_close_v2(db); }
                GC.KeepAlive(progress);
            }
        }

        private static byte[] Utf8(string value) { return Encoding.UTF8.GetBytes(value + "\0"); }
        private static string Error(IntPtr db) { return "SQLite: " + Text(sqlite3_errmsg(db), 1024); }
        private static string Text(IntPtr pointer, int maximum) { return Text(pointer, maximum, false); }
        private static string Text(IntPtr pointer, int maximum, bool truncated)
        {
            if (pointer == IntPtr.Zero) return "";
            int size = 0; while (size < maximum && Marshal.ReadByte(pointer, size) != 0) size++;
            var bytes = new byte[size]; Marshal.Copy(pointer, bytes, 0, size);
            if (!truncated) return Encoding.UTF8.GetString(bytes);
            var chars = new char[size]; int usedBytes, usedChars; bool completed;
            Encoding.UTF8.GetDecoder().Convert(bytes, 0, size, chars, 0, chars.Length, false, out usedBytes, out usedChars, out completed);
            return new string(chars, 0, usedChars);
        }
    }
}
