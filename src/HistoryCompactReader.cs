using System.Threading;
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

        private HistoryReader OpenReader(string root, HistoryStorageConfiguration settings,long deadline=0, CancellationToken token=default(CancellationToken))
        {
            token.ThrowIfCancellationRequested();
            lock (readerGate)
            {
                while (idleReaders.Count > 0)
                {
                    var reader = idleReaders.Pop();
                    if (reader.Revision == settings.Revision &&
                        Stopwatch.GetTimestamp() - reader.ReturnedAt < 45L * Stopwatch.Frequency)
                    {reader.Deadline=deadline;reader.Token=token;return reader;}
                    reader.Close();
                }
            }
            return new HistoryReader(this, new HistoryPostgresClient(root, settings, true), settings.Revision){Deadline=deadline, Token=token};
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
            internal long ReturnedAt,Deadline;
            internal CancellationToken Token;
            // A reader is leased to one request at a time. Layout hashes identify immutable field definitions.
            internal Dictionary<string,string[][]> LayoutFields=new Dictionary<string,string[][]>(StringComparer.Ordinal);

            internal HistoryReader(CompactHistoryStore store, HistoryPostgresClient database, string revision)
            { this.store = store; this.database = database; Revision = revision; }

            internal List<Dictionary<string, string>> Query(string sql, params string[] arguments)
            {
                try
                {
                    long statement=HistoryPostgresClient.Deadline(15);
                    return database.QueryRead(sql,Deadline==0?statement:Math.Min(Deadline,statement),Token,arguments);
                }
                catch { healthy = false; throw; }
            }

            internal List<CompactDatabaseFrame> QueryFrames(string sql, params string[] arguments)
            {
                try
                {
                    long statement=HistoryPostgresClient.Deadline(15);
                    return database.QueryFrames(sql,Deadline==0?statement:Math.Min(Deadline,statement),Token,arguments);
                }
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
                    try { database.QueryRead("ROLLBACK",HistoryPostgresClient.Deadline(1)); }
                    catch (InvalidOperationException) { healthy=false; }
                    finally { transaction = false; }
                }
                Token=CancellationToken.None;
                if (healthy) store.ReturnReader(this);
                else Close();
            }
        }
    }
}
