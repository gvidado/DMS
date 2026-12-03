using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace TelemetryMonitor
{
    internal sealed partial class CompactHistoryStore
    {
        private readonly object readerGate = new object();
        private readonly Stack<HistoryReader> idleReaders = new Stack<HistoryReader>();
        private bool readersClosed;

        private HistoryReader OpenReader(string root, HistoryStorageConfiguration settings)
        {
            lock (readerGate)
            {
                while (idleReaders.Count > 0)
                {
                    var reader = idleReaders.Pop();
                    if (reader.Revision == settings.Revision &&
                        Stopwatch.GetTimestamp() - reader.ReturnedAt < 45L * Stopwatch.Frequency)
                        return reader;
                    reader.Close();
                }
            }
            return new HistoryReader(this, new HistoryPostgresClient(root, settings), settings.Revision);
        }

        private void ReturnReader(HistoryReader reader)
        {
            lock (readerGate)
            {
                if (!readersClosed && idleReaders.Count < 4)
                {
                    reader.ReturnedAt = Stopwatch.GetTimestamp();
                    idleReaders.Push(reader);
                    return;
                }
            }
            reader.Close();
        }

        private void CloseReaders()
        {
            lock (readerGate)
            {
                readersClosed = true;
                while (idleReaders.Count > 0) idleReaders.Pop().Close();
            }
        }

        private sealed class HistoryReader : IDisposable
        {
            private readonly CompactHistoryStore store;
            private readonly HistoryPostgresClient database;
            private bool healthy = true, ready, packetMetadata, transaction;
            internal readonly string Revision;
            internal long ReturnedAt;

            internal HistoryReader(CompactHistoryStore store, HistoryPostgresClient database, string revision)
            { this.store = store; this.database = database; Revision = revision; }

            internal List<Dictionary<string, string>> Query(string sql, params string[] arguments)
            {
                try { return database.Query(sql, arguments); }
                catch { healthy = false; throw; }
            }

            internal bool HasTables()
            {
                if (!ready) ready = Query(TableAvailabilitySql)[0]["ready"] == "t";
                return ready;
            }

            internal bool HasPacketMetadata()
            {
                if(!packetMetadata)packetMetadata=Query(PacketMetadataSql)[0]["ready"]=="t";
                return packetMetadata;
            }

            internal void BeginSnapshot()
            {
                Query("BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY");
                transaction = true;
            }

            internal void Close() { database.Dispose(); }

            public void Dispose()
            {
                if (healthy && transaction)
                {
                    try { Query("ROLLBACK"); }
                    catch (InvalidOperationException) { }
                    finally { transaction = false; }
                }
                if (healthy) store.ReturnReader(this);
                else Close();
            }
        }
    }
}
