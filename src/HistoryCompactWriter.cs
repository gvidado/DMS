using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;

namespace TelemetryMonitor
{
    internal sealed partial class CompactHistoryStore : IDisposable
    {
        private const string Schema = "td_history_compact.";
        private ConditionalWeakTable<Parameter[], Layout> layouts = new ConditionalWeakTable<Parameter[], Layout>();
        private readonly HashSet<string> knownChoices = new HashSet<string>(StringComparer.Ordinal);
        private HistoryPostgresClient writer;
        private string writerRevision;

        private sealed class Layout { internal string Revision; internal long Id; }

        private void OpenWriter(string root, HistoryStorageConfiguration settings)
        {
            if (writer != null && writerRevision == settings.Revision) return;
            Dispose();
            writer = new HistoryPostgresClient(root, settings);
            try
            {
                if (!HasTables(writer))
                    writer.Query(File.ReadAllText(Path.Combine(root, "database", "history-schema-compact.sql")));
                writerRevision = settings.Revision;
            }
            catch { Dispose(); throw; }
        }

        internal static bool HasTables(HistoryPostgresClient database)
        {
            return database.Query("SELECT pg_catalog.to_regclass('td_history_compact.writer_checkpoint') IS NOT NULL AS ready")[0]["ready"] == "t";
        }

        private long SaveLayout(Parameter[] fields, Dictionary<Parameter[], long> added)
        {
            Layout cached;
            if (layouts.TryGetValue(fields, out cached) && cached.Revision == writerRevision) return cached.Id;
            long id;
            if (added.TryGetValue(fields, out id)) return id;
            var definition = fields.Select(field => new[] { field.Reference, field.Name ?? "", field.Unit ?? "" }).ToArray();
            byte[] data = Encoding.UTF8.GetBytes(HistoryJson.Encode(definition));
            string hash = HistoryText.Hash(data);
            var result = writer.Query("INSERT INTO " + Schema + "layouts(hash,fields) VALUES($1,$2) ON CONFLICT(hash) DO NOTHING RETURNING id",
                hash, SqlBytes(Pack(data)));
            if (result.Count == 0)
                result = writer.Query("SELECT id FROM " + Schema + "layouts WHERE hash=$1", hash);
            id = Int64.Parse(result[0]["id"], CultureInfo.InvariantCulture);
            added.Add(fields, id);
            return id;
        }

        private void AddWriterChoice(List<string[]> rows, HashSet<string> changes, string kind, string value, string label)
        {
            if (String.IsNullOrEmpty(value)) return;
            string key = kind + "\n" + value;
            if (!knownChoices.Contains(key) && changes.Add(key)) rows.Add(new[] { kind, value, label ?? value });
        }

        private static string SqlNumber(long number) { return number.ToString(CultureInfo.InvariantCulture); }

        private static string SqlBytes(byte[] bytes)
        {
            const string digits = "0123456789abcdef";
            var hex = new char[2 + bytes.Length * 2];
            hex[0] = '\\'; hex[1] = 'x';
            for (int i = 0; i < bytes.Length; i++)
            {
                hex[2 + i * 2] = digits[bytes[i] >> 4];
                hex[3 + i * 2] = digits[bytes[i] & 15];
            }
            return new string(hex);
        }

        private static byte[] ReadBytes(string hex)
        {
            if (hex == null || !hex.StartsWith(@"\x", StringComparison.Ordinal) || (hex.Length & 1) != 0)
                throw new InvalidDataException("历史记录的二进制字段无效");
            var bytes = new byte[(hex.Length - 2) / 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                int high = hex[2 + i * 2], low = hex[3 + i * 2];
                bytes[i] = (byte)(((high <= '9' ? high - '0' : high - 'a' + 10) << 4) |
                    (low <= '9' ? low - '0' : low - 'a' + 10));
            }
            return bytes;
        }

        private void InsertRows(string target, List<string[]> rows, string conflict = "")
        {
            // Keep batches comfortably below libpq's parameter limit, including large option catalogs.
            for (int first = 0; first < rows.Count; first += 250)
            {
                var sql = new StringBuilder("INSERT INTO " + Schema + target + " VALUES ");
                var args = new List<string>();
                int end = Math.Min(first + 250, rows.Count);
                for (int row = first; row < end; row++)
                {
                    if (row != first) sql.Append(',');
                    sql.Append('(');
                    for (int column = 0; column < rows[row].Length; column++)
                    {
                        if (column != 0) sql.Append(',');
                        args.Add(rows[row][column]);
                        sql.Append('$').Append(args.Count.ToString(CultureInfo.InvariantCulture));
                    }
                    sql.Append(')');
                }
                sql.Append(conflict);
                writer.Query(sql.ToString(), args.ToArray());
            }
        }

        internal bool Append(string root, HistoryStorageConfiguration settings, List<HistoryRecord> records)
        {
            OpenWriter(root, settings);
            var newLayouts = new Dictionary<Parameter[], long>();
            var addedChoices = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                writer.Query("BEGIN; SET LOCAL synchronous_commit=on");
                var checkpoint = writer.Query("INSERT INTO " + Schema + "writer_checkpoint AS checkpoint(boot,last_batch) VALUES($1,$2) " +
                    "ON CONFLICT(boot) DO UPDATE SET last_batch=excluded.last_batch WHERE checkpoint.last_batch<>excluded.last_batch RETURNING last_batch",
                    records[0].Boot, records[0].Id);
                if (checkpoint.Count == 0)
                {
                    writer.Query("ROLLBACK");
                    return true;
                }
                var samples = new List<string[]>();
                var packets = new List<string[]>();
                var commands = new List<string[]>();
                var choices = new List<string[]>();
                foreach (var record in records)
                {
                    string ticks = SqlNumber(EventTicks(record));
                    AddWriterChoice(choices, addedChoices, "sources", record.SourceIP, record.SourceIP);
                    if (record.Samples != null && record.Samples.Length > 0)
                    {
                        long layout = SaveLayout(record.CompactFields, newLayouts);
                        var data = Encode(record.Samples.Select(value => new[] { value.Value, value.ValueKind, value.Quality }).ToArray());
                        samples.Add(new[] { ticks, record.SourceIP, SqlNumber(layout), SqlBytes(data) });
                    }
                    if (CompletePacket(record))
                    {
                        string key = record.PacketId.Length == 0 ? "APID " + record.Apid : record.PacketId;
                        string name = record.PacketName.Length == 0 ? key : record.PacketName;
                        packets.Add(new[] { ticks, record.SourceIP, SqlNumber(record.SourcePort), record.DestinationIP, SqlNumber(record.DestinationPort),
                            key, name, SqlNumber(record.OuterSourceId), SqlNumber(Protocol.U16(record.PayloadBytes, 0) & 2047),
                            SqlNumber(Protocol.U16(record.PayloadBytes, 2) & 16383), record.Status, SqlBytes(Pack(record.PayloadBytes)) });
                        AddWriterChoice(choices, addedChoices, "packets", key, name);
                        AddWriterChoice(choices, addedChoices, "statuses", record.Status, record.Status);
                        AddWriterChoice(choices, addedChoices, "destinations", record.DestinationIP, record.DestinationIP);
                    }
                    if (record.Kind == "COMMAND_CAPTURE")
                    {
                        var codes = record.CompactCommandCodes ?? new string[0];
                        var names = record.CompactCommandNames ?? new string[0];
                        commands.Add(new[] { ticks, record.SourceIP, SqlNumber(record.SourcePort), record.DestinationIP, SqlNumber(record.DestinationPort),
                            HistoryJson.Encode(codes), HistoryJson.Encode(names), SqlNumber(record.StoredPayloadLength) });
                        string label = String.Join(" / ", names);
                        foreach (string code in codes) AddWriterChoice(choices, addedChoices, "commands", code, label.Length == 0 ? code : code + " " + label);
                        foreach (string name in names) AddWriterChoice(choices, addedChoices, "commands", name, name);
                        AddWriterChoice(choices, addedChoices, "destinations", record.DestinationIP, record.DestinationIP);
                    }
                }
                InsertRows("parameters(ticks,source,layout,data)", samples);
                InsertRows("packets(ticks,source,source_port,destination,destination_port,packet_key,packet_name,outer_source,apid,sequence,status,data)", packets);
                InsertRows("commands(ticks,source,source_port,destination,destination_port,codes,names,length)", commands);
                InsertRows("choices(kind,value,label)", choices, " ON CONFLICT(kind,value) DO NOTHING");
                writer.Query("COMMIT");
            }
            catch { Dispose(); throw; }
            foreach (var entry in newLayouts)
            {
                layouts.Remove(entry.Key);
                layouts.Add(entry.Key, new Layout { Revision = writerRevision, Id = entry.Value });
            }
            knownChoices.UnionWith(addedChoices);
            return newLayouts.Count > 0 || addedChoices.Count > 0;
        }

        public void Dispose()
        {
            if (writer != null) { writer.Dispose(); writer = null; }
            writerRevision = null;
            layouts = new ConditionalWeakTable<Parameter[], Layout>();
            knownChoices.Clear();
        }
    }
}
