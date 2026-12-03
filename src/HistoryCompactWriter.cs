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
        private const string TableAvailabilitySql = "SELECT pg_catalog.to_regclass('td_history_compact.writer_checkpoint') IS NOT NULL AS ready";
        private const string PacketMetadataSql = "SELECT EXISTS(SELECT 1 FROM pg_catalog.pg_attribute WHERE attrelid=pg_catalog.to_regclass('td_history_compact.layouts') AND attname='packet_key' AND NOT attisdropped) AS ready";
        private ConditionalWeakTable<Parameter[], Dictionary<string,long>> layouts = new ConditionalWeakTable<Parameter[], Dictionary<string,long>>();
        private readonly HashSet<string> knownChoices = new HashSet<string>(StringComparer.Ordinal);
        private HistoryPostgresClient writer;
        private string writerRevision;

        private void OpenWriter(string root, HistoryStorageConfiguration settings)
        {
            if (writer != null && writerRevision == settings.Revision) return;
            CloseWriter();
            writer = new HistoryPostgresClient(root, settings);
            try
            {
                if (writer.Query(PacketMetadataSql)[0]["ready"] != "t")
                    writer.Query(File.ReadAllText(Path.Combine(root, "database", "history-schema-compact.sql")));
                writerRevision = settings.Revision;
            }
            catch { CloseWriter(); throw; }
        }

        private long SaveLayout(HistoryRecord record, string packetKey, string packetName, Dictionary<Parameter[], Dictionary<string,long>> added)
        {
            var fields=record.CompactFields;
            var packetIdentity=packetKey+"\n"+packetName;
            long id;
            Dictionary<string,long> cached;
            if(layouts.TryGetValue(fields,out cached)&&cached.TryGetValue(packetIdentity,out id))return id;
            Dictionary<string,long> pending;
            if(!added.TryGetValue(fields,out pending))added[fields]=pending=new Dictionary<string,long>(StringComparer.Ordinal);
            if(pending.TryGetValue(packetIdentity,out id))return id;
            var definition = fields.Select(field => new[] { field.Reference, field.Name ?? "", field.Unit ?? "" }).ToArray();
            string fieldsJson=HistoryJson.Encode(definition);
            string hash = HistoryText.Hash(HistoryJson.Encode(new[]{packetKey,packetName})+"\n"+fieldsJson);
            var result = writer.Execute("INSERT INTO " + Schema + "layouts(hash,fields,packet_key,packet_name) VALUES($1,$2::bytea,$3,$4) ON CONFLICT(hash) DO NOTHING RETURNING id",
                new object[] { hash, Pack(Encoding.UTF8.GetBytes(fieldsJson)), packetKey, packetName });
            if (result.Count == 0)
                result = writer.Query("SELECT id FROM " + Schema + "layouts WHERE hash=$1", hash);
            id = Int64.Parse(result[0]["id"], CultureInfo.InvariantCulture);
            pending.Add(packetIdentity,id);
            return id;
        }

        private void AddWriterChoice(List<object[]> rows, HashSet<string> changes, string kind, string value, string label)
        {
            if (String.IsNullOrEmpty(value)) return;
            string key = kind + "\n" + value;
            if (!knownChoices.Contains(key) && changes.Add(key)) rows.Add(new[] { kind, value, label ?? value });
        }

        private static string SqlNumber(long number) { return number.ToString(CultureInfo.InvariantCulture); }

        private void InsertRows(string target, List<object[]> rows, string conflict = "")
        {
            // Keep batches comfortably below libpq's parameter limit, including large option catalogs.
            for (int first = 0; first < rows.Count; first += 250)
            {
                var sql = new StringBuilder("INSERT INTO " + Schema + target + " VALUES ");
                var args = new List<object>();
                int end = Math.Min(first + 250, rows.Count);
                for (int row = first; row < end; row++)
                {
                    if (row != first) sql.Append(',');
                    sql.Append('(');
                    for (int column = 0; column < rows[row].Length; column++)
                    {
                        if (column != 0) sql.Append(',');
                        args.Add(rows[row][column]);
                        sql.Append('$').Append(SqlNumber(args.Count));
                        if (rows[row][column] is byte[]) sql.Append("::bytea");
                    }
                    sql.Append(')');
                }
                sql.Append(conflict);
                writer.Execute(sql.ToString(), args.ToArray());
            }
        }

        internal bool Append(string root, HistoryStorageConfiguration settings, List<HistoryRecord> records)
        {
            OpenWriter(root, settings);
            var newLayouts = new Dictionary<Parameter[], Dictionary<string,long>>();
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
                var samples = new List<object[]>();
                var packets = new List<object[]>();
                var commands = new List<object[]>();
                var choices = new List<object[]>();
                foreach (var record in records)
                {
                    string ticks = SqlNumber(EventTicks(record));
                    string key = record.PacketId.Length == 0 ? "APID " + record.Apid : record.PacketId;
                    string name = record.PacketName.Length == 0 ? key : record.PacketName;
                    if (record.CompactReadings != null && record.CompactReadings.Length > 0)
                    {
                        long layout = SaveLayout(record,key,name,newLayouts);
                        var data = Encode(record.CompactReadings.Select(value => new[] { value.EngineeringText, value.EngineeringKind, value.Status }).ToArray());
                        samples.Add(new object[] { ticks, SqlNumber(layout), data });
                    }
                    if (CompletePacket(record))
                    {
                        packets.Add(new object[] { ticks, SqlNumber(record.SourcePort), record.DestinationIP, SqlNumber(record.DestinationPort),
                            key, name, SqlNumber(record.OuterSourceId), SqlNumber(Protocol.U16(record.PayloadBytes, 0) & 2047),
                            SqlNumber(Protocol.U16(record.PayloadBytes, 2) & 16383), record.Status, Pack(record.PayloadBytes) });
                        AddWriterChoice(choices, addedChoices, "packets", key, name);
                        AddWriterChoice(choices, addedChoices, "statuses", record.Status, record.Status);
                        AddWriterChoice(choices, addedChoices, "destinations", record.DestinationIP, record.DestinationIP);
                    }
                    if (record.Kind == "COMMAND_CAPTURE")
                    {
                        var codes = record.CompactCommandCodes ?? new string[0];
                        var names = record.CompactCommandNames ?? new string[0];
                        commands.Add(new[] { ticks, SqlNumber(record.SourcePort), record.DestinationIP, SqlNumber(record.DestinationPort),
                            HistoryJson.Encode(codes), HistoryJson.Encode(names), SqlNumber(record.StoredPayloadLength) });
                        string label = String.Join(" / ", names);
                        foreach (string code in codes) AddWriterChoice(choices, addedChoices, "commands", code, label.Length == 0 ? code : code + " " + label);
                        foreach (string commandName in names) AddWriterChoice(choices, addedChoices, "commands", commandName, commandName);
                        AddWriterChoice(choices, addedChoices, "destinations", record.DestinationIP, record.DestinationIP);
                    }
                }
                InsertRows("parameters(ticks,layout,data)", samples);
                InsertRows("packets(ticks,source_port,destination,destination_port,packet_key,packet_name,outer_source,apid,sequence,status,data)", packets);
                InsertRows("commands(ticks,source_port,destination,destination_port,codes,names,length)", commands);
                InsertRows("choices(kind,value,label)", choices, " ON CONFLICT(kind,value) DO NOTHING");
                writer.Query("COMMIT");
            }
            catch { CloseWriter(); throw; }
            foreach (var entry in newLayouts)
            {
                var cache=layouts.GetValue(entry.Key,_=>new Dictionary<string,long>(StringComparer.Ordinal));
                foreach(var packet in entry.Value)cache[packet.Key]=packet.Value;
            }
            knownChoices.UnionWith(addedChoices);
            return newLayouts.Count > 0 || addedChoices.Count > 0;
        }

        public void Dispose()
        {
            CloseWriter();
            CloseReaders();
        }

        private void CloseWriter()
        {
            if (writer != null) { writer.Dispose(); writer = null; }
            writerRevision = null;
            layouts = new ConditionalWeakTable<Parameter[], Dictionary<string,long>>();
            knownChoices.Clear();
        }
    }
}
