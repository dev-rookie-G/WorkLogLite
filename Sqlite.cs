using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Diagnostics;
using System.Threading;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace WorkLogLite
{
    internal sealed class Sqlite : IDisposable
    {
        private IntPtr db;
        private const string Library = "winsqlite3.dll";
        private const CallingConvention C = CallingConvention.Cdecl;

        [DllImport(Library, CallingConvention = C, CharSet = CharSet.Unicode)]
        private static extern int sqlite3_open16(string path, out IntPtr db);
        [DllImport(Library, CallingConvention = C)]
        private static extern int sqlite3_open_v2(byte[] path, out IntPtr db, int flags, IntPtr vfs);
        [DllImport(Library, CallingConvention = C)]
        private static extern int sqlite3_busy_timeout(IntPtr db, int milliseconds);
        [DllImport(Library, CallingConvention = C)] private static extern int sqlite3_close(IntPtr db);
        [DllImport(Library, CallingConvention = C)] private static extern IntPtr sqlite3_errmsg16(IntPtr db);
        [DllImport(Library, CallingConvention = C, CharSet = CharSet.Unicode)]
        private static extern int sqlite3_prepare16_v2(IntPtr db, string sql, int size, out IntPtr stmt, IntPtr tail);
        [DllImport(Library, CallingConvention = C, CharSet = CharSet.Unicode)]
        private static extern int sqlite3_bind_text16(IntPtr stmt, int index, string value, int length, IntPtr destroy);
        [DllImport(Library, CallingConvention = C)] private static extern int sqlite3_step(IntPtr stmt);
        [DllImport(Library, CallingConvention = C)] private static extern int sqlite3_finalize(IntPtr stmt);
        [DllImport(Library, CallingConvention = C)] private static extern int sqlite3_column_count(IntPtr stmt);
        [DllImport(Library, CallingConvention = C)] private static extern IntPtr sqlite3_column_text16(IntPtr stmt, int col);
        [DllImport(Library, CallingConvention = C)] private static extern int sqlite3_column_bytes16(IntPtr stmt, int col);
        [DllImport(Library, CallingConvention = C)] private static extern int sqlite3_get_autocommit(IntPtr db);
        [DllImport(Library, CallingConvention = C)] private static extern IntPtr sqlite3_backup_init(IntPtr target, string targetName, IntPtr source, string sourceName);
        [DllImport(Library, CallingConvention = C)] private static extern int sqlite3_backup_step(IntPtr backup, int pages);
        [DllImport(Library, CallingConvention = C)] private static extern int sqlite3_backup_finish(IntPtr backup);

        public Sqlite(string path, bool readOnly = false)
        {
            try
            {
                Verify(readOnly ? sqlite3_open_v2(Encoding.UTF8.GetBytes(path + "\0"), out db, 1, IntPtr.Zero)
                    : sqlite3_open16(path, out db), 0);
                // Give a concurrent online backup's short read step time to release its lock.
                Verify(sqlite3_busy_timeout(db, 40), 0);
            }
            catch { Dispose(); throw; }
        }

        private void Verify(int result, int expected)
        {
            if (result != expected)
                throw new InvalidOperationException("SQLite (" + result + ") " +
                    (db == IntPtr.Zero ? "无法打开数据库" : Marshal.PtrToStringUni(sqlite3_errmsg16(db))));
        }

        public List<string[]> Query(string sql, params object[] parameters)
        {
            IntPtr statement;
            Verify(sqlite3_prepare16_v2(db, sql, -1, out statement, IntPtr.Zero), 0);
            try
            {
                for (int i = 0; i < parameters.Length; i++)
                {
                    string value = parameters[i] == null ? null : Convert.ToString(parameters[i], CultureInfo.InvariantCulture);
                    Verify(sqlite3_bind_text16(statement, i + 1, value, value == null ? 0 : value.Length * 2,
                        new IntPtr(-1)), 0);
                }
                var rows = new List<string[]>();
                int result;
                while ((result = sqlite3_step(statement)) == 100)
                {
                    var row = new string[sqlite3_column_count(statement)];
                    for (int i = 0; i < row.Length; i++)
                    {
                        IntPtr value = sqlite3_column_text16(statement, i);
                        if (value != IntPtr.Zero) row[i] = Marshal.PtrToStringUni(value, sqlite3_column_bytes16(statement, i) / 2);
                    }
                    rows.Add(row);
                }
                Verify(result, 101);
                return rows;
            }
            finally { sqlite3_finalize(statement); }
        }

        public void Transaction(Action change, bool readOnly = false)
        {
            Query(readOnly ? "BEGIN" : "BEGIN IMMEDIATE");
            try
            {
                change();
                Query("COMMIT");
            }
            catch
            {
                if (sqlite3_get_autocommit(db) == 0) Query("ROLLBACK");
                throw;
            }
        }

        public void Backup(string path)
        {
            using (var target = new Sqlite(path))
            {
                IntPtr backup = sqlite3_backup_init(target.db, "main", db, "main");
                if (backup == IntPtr.Zero) throw new InvalidOperationException("无法创建一致性数据库备份。");
                int result;
                int finished;
                try
                {
                    var elapsed = Stopwatch.StartNew();
                    do
                    {
                        result = sqlite3_backup_step(backup, 16);
                        if (result == 5 || result == 6) Thread.Sleep(5);
                        else if (result == 0) Thread.Yield();
                    }
                    while ((result == 0 || result == 5 || result == 6) && elapsed.ElapsedMilliseconds < 30000);
                }
                finally { finished = sqlite3_backup_finish(backup); }
                target.Verify(result, 101);
                target.Verify(finished, 0);
            }
        }

        public void Dispose()
        {
            if (db == IntPtr.Zero) return;
            sqlite3_close(db);
            db = IntPtr.Zero;
        }
    }
}
