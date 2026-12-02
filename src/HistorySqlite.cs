using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace TelemetryMonitor
{
    internal sealed class HistorySqlite : IDisposable
    {
        private IntPtr database;
        private const string Library = "winsqlite3.dll";
        private const int Ok = 0, Row = 100, Done = 101;
        private static readonly IntPtr Transient = new IntPtr(-1);

        [DllImport(Library, CallingConvention=CallingConvention.Cdecl)]
        private static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);
        [DllImport(Library, CallingConvention=CallingConvention.Cdecl)]
        private static extern int sqlite3_close(IntPtr db);
        [DllImport(Library, CallingConvention=CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_errmsg16(IntPtr db);
        [DllImport(Library, CallingConvention=CallingConvention.Cdecl)]
        private static extern int sqlite3_busy_timeout(IntPtr db, int milliseconds);
        [DllImport(Library, CallingConvention=CallingConvention.Cdecl)]
        private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int length, out IntPtr statement, IntPtr tail);
        [DllImport(Library, CallingConvention=CallingConvention.Cdecl)]
        private static extern int sqlite3_finalize(IntPtr statement);
        [DllImport(Library, CallingConvention=CallingConvention.Cdecl)]
        private static extern int sqlite3_step(IntPtr statement);
        [DllImport(Library, CallingConvention=CallingConvention.Cdecl)]
        private static extern int sqlite3_reset(IntPtr statement);
        [DllImport(Library, CallingConvention=CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_int64(IntPtr statement, int index, long value);
        [DllImport(Library, CallingConvention=CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_text(IntPtr statement, int index, byte[] text, int length, IntPtr destructor);
        [DllImport(Library, CallingConvention=CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_blob(IntPtr statement, int index, byte[] bytes, int length, IntPtr destructor);
        [DllImport(Library, CallingConvention=CallingConvention.Cdecl)]
        private static extern long sqlite3_column_int64(IntPtr statement, int index);
        [DllImport(Library, CallingConvention=CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_text16(IntPtr statement, int index);
        [DllImport(Library, CallingConvention=CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_blob(IntPtr statement, int index);
        [DllImport(Library, CallingConvention=CallingConvention.Cdecl)]
        private static extern int sqlite3_column_bytes(IntPtr statement, int index);

        internal HistorySqlite(string file, bool writable)
        {
            try
            {
                Check(sqlite3_open_v2(Utf8(file), out database, writable ? 6 : 1, IntPtr.Zero));
                Check(sqlite3_busy_timeout(database, 4000));
            }
            catch (DllNotFoundException error)
            {
                throw new IOException("系统缺少 Windows SQLite 组件 winsqlite3.dll", error);
            }
            catch { Dispose(); throw; }
        }

        private static byte[] Utf8(string value) { return Encoding.UTF8.GetBytes((value ?? "") + "\0"); }

        private void Check(int result)
        {
            if (result == Ok) return;
            string message = database == IntPtr.Zero ? "" : Marshal.PtrToStringUni(sqlite3_errmsg16(database));
            throw new IOException("轻量历史库错误 " + result + "：" + message);
        }

        internal Statement Prepare(string sql)
        {
            IntPtr statement;
            Check(sqlite3_prepare_v2(database, Utf8(sql), -1, out statement, IntPtr.Zero));
            return new Statement(this, statement);
        }

        internal void Execute(string sql) { using (var statement = Prepare(sql)) while (statement.Read()) {} }

        public void Dispose()
        {
            if (database != IntPtr.Zero) { sqlite3_close(database); database = IntPtr.Zero; }
        }

        internal sealed class Statement : IDisposable
        {
            private readonly HistorySqlite owner;
            private IntPtr handle;

            internal Statement(HistorySqlite owner, IntPtr handle) { this.owner = owner; this.handle = handle; }
            internal void Set(int index, long value) { owner.Check(sqlite3_bind_int64(handle, index, value)); }
            internal void Set(int index, string value)
            {
                byte[] bytes = Utf8(value);
                owner.Check(sqlite3_bind_text(handle, index, bytes, bytes.Length - 1, Transient));
            }
            internal void Set(int index, byte[] value) { owner.Check(sqlite3_bind_blob(handle, index, value, value.Length, Transient)); }
            internal bool Read()
            {
                int status = sqlite3_step(handle);
                if (status == Row) return true;
                if (status == Done) return false;
                owner.Check(status);
                return false;
            }
            // Each insert assigns every parameter again before stepping.
            internal void Insert() { if (Read()) throw new IOException("不能把查询作为历史写入执行"); owner.Check(sqlite3_reset(handle)); }
            internal void Rewind() { owner.Check(sqlite3_reset(handle)); }
            internal long Number(int index) { return sqlite3_column_int64(handle, index); }
            internal string Text(int index) { return Marshal.PtrToStringUni(sqlite3_column_text16(handle, index)) ?? ""; }
            internal byte[] Blob(int index)
            {
                IntPtr data = sqlite3_column_blob(handle, index);
                var buffer = new byte[sqlite3_column_bytes(handle, index)];
                if (buffer.Length > 0) Marshal.Copy(data, buffer, 0, buffer.Length);
                return buffer;
            }
            public void Dispose() { if (handle != IntPtr.Zero) { sqlite3_finalize(handle); handle = IntPtr.Zero; } }
        }
    }
}
