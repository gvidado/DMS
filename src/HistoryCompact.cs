using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace TelemetryMonitor
{
    internal sealed class CompactHistoryCursor
    {
        internal long Ticks, Id;

        internal string Encode(HistoryQuery query)
        {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(HistoryJson.Encode(new[]{
                query.Fingerprint()+"/postgres", Ticks.ToString(CultureInfo.InvariantCulture),
                "", Id.ToString(CultureInfo.InvariantCulture),
                "", "", "", query.Start, query.End
            })));
        }
        internal static CompactHistoryCursor Decode(HistoryQuery query)
        {
            if (query.Cursor.Length == 0) return new CompactHistoryCursor();
            var parts=HistoryJson.Decode<string[]>(Encoding.UTF8.GetString(Convert.FromBase64String(query.Cursor)));
            long ticks,id;
            if (parts[0]!=query.Fingerprint()+"/postgres" || !Int64.TryParse(parts[1],out ticks) ||
                !Int64.TryParse(parts[3],out id) || ticks<0 || ticks>DateTime.MaxValue.Ticks || id<1)
                throw new ArgumentException("分页已过期，请重新查询");
            return new CompactHistoryCursor{Ticks=ticks,Id=id};
        }
    }

    internal sealed class CompactHistoryHit
    {
        internal long Ticks, Id;

        internal Dictionary<string, object> Row;
        internal string[] Cells;
    }

    internal struct CompactDatabaseFrame
    {
        internal long Id, Ticks, Layout;
        internal byte[] Data;
    }

    internal sealed class CompactHistoryChoice
    {
        public string value, label, name, code, @namespace, unit, packetId, packetName;
    }

    internal sealed class HistoryColumnWindow
    {
        internal int Offset,Size,Total;
    }

    internal sealed partial class CompactHistoryStore
    {
        private static byte[] Pack(byte[] plain)
        {
            using(var buffer=new MemoryStream())
            {
                buffer.WriteByte(1);
                using(var gzip=new DeflateStream(buffer,CompressionLevel.Fastest,true))gzip.Write(plain,0,plain.Length);
                if(buffer.Length<=plain.Length)return buffer.ToArray();
            }
            var result=new byte[plain.Length+1];
            Buffer.BlockCopy(plain,0,result,1,plain.Length);
            return result;
        }
        private static byte[] Unpack(byte[] stored)
        {
            if(stored.Length==0)throw new InvalidDataException("历史数据内容为空");
            if(stored[0]==0){var plain=new byte[stored.Length-1];Buffer.BlockCopy(stored,1,plain,0,plain.Length);return plain;}
            if(stored[0]!=1)throw new InvalidDataException("历史数据压缩标识无效");
            using(var input=new MemoryStream(stored,1,stored.Length-1))
            using(var deflate=new DeflateStream(input,CompressionMode.Decompress))
            using(var output=new MemoryStream())
            {
                var part=new byte[8192];int count;
                while((count=deflate.Read(part,0,part.Length))>0)
                {
                    if(output.Length+count>64*1024*1024)throw new InvalidDataException("历史记录解压后过大");
                    output.Write(part,0,count);
                }
                return output.ToArray();
            }
        }
        private static byte[] Encode(object value) { return Pack(Encoding.UTF8.GetBytes(HistoryJson.Encode(value))); }
        private static T Decode<T>(byte[] content) { return HistoryJson.Decode<T>(Encoding.UTF8.GetString(Unpack(content))); }

        internal static bool CompletePacket(HistoryRecord record)
        {
            var bytes=record.PayloadBytes;
            return bytes!=null&&bytes.Length>=7&&Protocol.U16(bytes,4)+7==bytes.Length;
        }
        private static long EventTicks(HistoryRecord record)
        {return record.TimeBasis=="PCAP_CAPTURE"?record.ObservedTicks:record.ReceivedTicks;}

        private static string Table(string type)
        {
            switch(type){case "wide":return "parameters";case "packets":return "packets";case "commands":return "commands";
                default:throw new ArgumentException("轻量历史仅支持参数、SPP包和指令查询");}
        }
        private static string Fields(string type)
        {
            switch(type)
            {
                case "wide":return "id,ticks,layout";
                case "packets":return "id,ticks,source_port,destination,destination_port,packet_key,packet_name,outer_source,apid,sequence,status";
                default:return "id,ticks,source_port,destination,destination_port,codes,names,length";
            }
        }
        private static long TimeBound(string value) { return DateTime.Parse(value,CultureInfo.InvariantCulture,DateTimeStyles.AdjustToUniversal).Ticks; }
        private static bool Includes(HistorySelection selection,string value,string name="",bool allowContains=false)
        {
            if(selection.Values.Length==0)return true;
            if(allowContains&&!selection.IsList)
                return (value+" "+name).IndexOf(selection.Values[0],StringComparison.OrdinalIgnoreCase)>=0;
            return selection.Contains(value);
        }
        private static string Stream(string reference)
        {int separator=reference.IndexOf('.');return separator<0?"":reference.Substring(0,separator);}
        private static bool ParameterMatches(HistoryQuery query,string[] definition)
        {return Includes(query.Selection("namespace"),Stream(definition[0]))&&Includes(query.Selection("parameter"),definition[0],definition[1],true);}

        private const string UnknownPacket = "__unknown_packet__";
        private sealed class StoredLayout
        {
            internal string PacketId, PacketName;
            internal string[][] Fields;
        }

        private static Dictionary<long, StoredLayout> ReadLayouts(HistoryReader database)
        {
            // Pre-upgrade rows and databases deliberately lack packet ownership.
            string columns=database.HasPacketMetadata()?",packet_key,packet_name":",NULL AS packet_key,NULL AS packet_name";
            return database.Query("SELECT id,pg_catalog.encode(fields,'base64') AS fields"+columns+" FROM "+Schema+"layouts")
                .ToDictionary(row=>Number(row,"id"),row=>new StoredLayout
                {
                    PacketId=String.IsNullOrEmpty(row["packet_key"])?UnknownPacket:row["packet_key"],
                    PacketName=String.IsNullOrEmpty(row["packet_name"])?"未记录":row["packet_name"],
                    Fields=Decode<string[][]>(Convert.FromBase64String(row["fields"]))
                });
        }

        private static long Number(Dictionary<string, string> row, string field)
        {
            long number;
            return Int64.TryParse(row[field], NumberStyles.Integer, CultureInfo.InvariantCulture, out number) ? number : 0;
        }

        private static Dictionary<string, object> Row(string type, Dictionary<string, string> record)
        {
            long ticks = Number(record, "ticks");
            return new Dictionary<string, object>
            {
                {"id", type + "/" + SqlNumber(ticks) + "/" + record["id"]},
                {"time", BeijingTime.Iso(new DateTime(ticks, DateTimeKind.Utc))},
                {"eventTicks", SqlNumber(ticks)},
                {"eventTimeSource", "服务器记录时间"}
            };
        }

        private static void SetRowEndpoint(Dictionary<string, object> row, Dictionary<string, string> record)
        {
            row["sourcePort"] = Number(record, "source_port");
            row["destinationIP"] = record["destination"];
            row["destinationPort"] = Number(record, "destination_port");
        }

        private static Dictionary<string, object> PacketRow(Dictionary<string, string> record)
        {
            var row = Row("packets", record);
            SetRowEndpoint(row, record);
            row["packetId"] = record["packet_key"]; row["packet"] = record["packet_name"];
            row["outerSourceId"] = Number(record, "outer_source"); row["apid"] = Number(record, "apid");
            row["sequence"] = Number(record, "sequence"); row["status"] = record["status"];
            row["direction"] = "RECEIVE"; row["kind"] = "PACKET";
            return row;
        }

        private static Dictionary<string, object> CommandRow(Dictionary<string, string> record, string[] codes, string[] names)
        {
            var row = Row("commands", record);
            SetRowEndpoint(row, record);
            row["codes"] = codes; row["names"] = names; row["length"] = Number(record, "length");
            row["evidence"] = "NPCAP_CAPTURE"; row["direction"] = "SEND_CAPTURE"; row["status"] = "OBSERVED";
            return row;
        }

        private static CompactHistoryHit ParameterHit(CompactDatabaseFrame frame, StoredLayout layout, int[] indices,
            int[] visibleIndices, HistorySelection quality, Dictionary<string,int> displayColumns)
        {
            var structured = displayColumns == null ? new Dictionary<string, object>(StringComparer.Ordinal) : null;
            var cells = displayColumns == null ? null : new string[displayColumns.Count+2];
            if(frame.Data!=null)
            {
                bool valueOnly = cells!=null && quality.Values.Length==0;
                bool matched=false;
                bool useProjection = valueOnly || visibleIndices.Length<=8 || visibleIndices.Length*4<layout.Fields.Length;
                CompactCurveFrame reader=null;
                string[][] stored=null;
                if(visibleIndices.Length>0)
                {
                    if(useProjection)reader=OpenCompactFrame(frame.Data);
                    else stored=Decode<string[][]>(frame.Data);
                }
                foreach(int i in visibleIndices)
                {
                    var item=reader!=null?reader.Read(i,valueOnly):i<stored.Length?stored[i]:null;
                    if(item==null||!Includes(quality,item[2]))continue;
                    matched=true;
                    string reference=layout.Fields[i][0];
                    if(cells!=null)cells[displayColumns[reference]+2]=item[0];
                    else structured[reference]=new Dictionary<string,object>
                        {{"value",item[0]},{"valueKind",item[1]},{"quality",item[2]}};
                }
                // An off-page column can still make the frame match a quality filter.
                if(!matched&&quality.Values.Length>0&&visibleIndices.Length<indices.Length)
                {
                    reader=stored==null?OpenCompactFrame(frame.Data):null;
                    foreach(int i in indices)
                    {
                        var item=reader!=null?reader.Read(i):i<stored.Length?stored[i]:null;
                        if(item!=null&&Includes(quality,item[2])){matched=true;break;}
                    }
                }
                if(!matched&&(visibleIndices.Length==indices.Length||quality.Values.Length>0))return null;
            }
            string time=BeijingTime.Iso(new DateTime(frame.Ticks,DateTimeKind.Utc));
            var hit = new CompactHistoryHit { Id=frame.Id, Ticks=frame.Ticks, Cells=cells };
            if(cells!=null){ cells[0]=time; cells[1]=layout.PacketName; }
            else hit.Row=new Dictionary<string,object>
            {
                {"id","wide/"+SqlNumber(frame.Ticks)+"/"+SqlNumber(frame.Id)}, {"time",time}, {"eventTicks",SqlNumber(frame.Ticks)},
                {"eventTimeSource","服务器记录时间"}, {"values",structured}, {"packetId",layout.PacketId}, {"packet",layout.PacketName}
            };
            return hit;
        }

        private static IEnumerable<CompactDatabaseFrame> ParameterFrames(HistoryReader database, HistoryQuery query,
            CompactHistoryCursor cursor, ICollection<long> layouts, int totalLayouts, ICollection<long> visibleLayouts, int batchSize)
        {
            long lower=query.AllTime?0:TimeBound(query.Start),upper=query.AllTime?DateTime.MaxValue.Ticks:TimeBound(query.End);
            var arguments=new List<string>{SqlNumber(upper),SqlNumber(Math.Max(lower,cursor.Ticks)),SqlNumber(lower>cursor.Ticks?0:cursor.Id)};
            string data="data",filter="";
            if(layouts.Count<totalLayouts)
            {
                arguments.Add("{"+String.Join(",",layouts.Select(SqlNumber))+"}");
                filter=" AND layout=ANY($"+SqlNumber(arguments.Count)+"::bigint[])";
            }
            if(visibleLayouts!=null)
            {
                arguments.Add("{"+String.Join(",",visibleLayouts.Select(SqlNumber))+"}");
                data="CASE WHEN layout=ANY($"+SqlNumber(arguments.Count)+"::bigint[]) THEN data END";
            }
            string sql="SELECT id,ticks,layout,"+data+" FROM "+Schema+"parameters WHERE ticks<=$1 AND (ticks,id)>($2,$3)"+
                filter+" ORDER BY ticks,id LIMIT "+SqlNumber(batchSize);
            var args=arguments.ToArray();
            while(true)
            {
                var batch=database.QueryFrames(sql,args);
                foreach(var row in batch)yield return row;
                if(batch.Count<batchSize)yield break;
                args[1]=SqlNumber(batch[batch.Count-1].Ticks);
                args[2]=SqlNumber(batch[batch.Count-1].Id);
            }
        }

        private static string MatchList(List<string> args, HistorySelection selection, string field)
        {
            if (selection.Values.Length == 0) return "";
            args.Add(selection.Json);
            return " AND " + field + " IN (SELECT pg_catalog.jsonb_array_elements_text($" + SqlNumber(args.Count) + "::jsonb))";
        }

        internal IEnumerable<CompactHistoryHit> Scan(string root, HistoryStorageConfiguration settings, HistoryQuery query,
            CompactHistoryCursor cursor, IDictionary<string, HistoryWideColumn> columns, bool includeColumns, bool unlimited = false,
            Action check = null, bool columnsOnly = false, HistoryColumnWindow window=null,long deadline=0)
        {
            if (!settings.CanQuery) yield break;
            if(deadline==0&&!unlimited)deadline=HistoryPostgresClient.Deadline(query.Size>500?35:12);
            using (var database = OpenReader(root, settings,deadline))
            {
                if (!database.HasTables()) yield break;
                database.BeginSnapshot();
                string type = query.Type;
                bool parameters = type == "wide";
                var layouts = parameters ? ReadLayouts(database) : null;
                var mapping = new Dictionary<long, int[]>();
                var visible = mapping;
                var packet = query.Selection("packet");
                if (parameters)
                {
                    foreach (var entry in layouts)
                    {
                        var layout=entry.Value;
                        if(!Includes(packet,layout.PacketId,layout.PacketName,true))continue;
                        var indices = Enumerable.Range(0, layout.Fields.Length).Where(i => ParameterMatches(query, layout.Fields[i])).ToArray();
                        if (indices.Length == 0) continue;
                        mapping.Add(entry.Key, indices);
                        if (!includeColumns) continue;
                        foreach (int i in indices)
                        {
                            var field = layout.Fields[i];
                            columns[field[0]] = new HistoryWideColumn { key = field[0], code = field[0], name = field[1], unit = field[2], label = field[0] + " " + field[1] };
                        }
                    }
                    if (mapping.Count == 0) yield break;
                    if(window!=null)
                    {
                        window.Total=columns.Count;
                        window.Offset=Math.Min(Math.Max(0,window.Offset),Math.Max(0,(columns.Count-1)/window.Size)*window.Size);
                        var kept=columns.Values.OrderBy(field=>field.code,StringComparer.Ordinal).Skip(window.Offset).Take(window.Size).ToArray();
                        var keys=new HashSet<string>(kept.Select(field=>field.key),StringComparer.Ordinal);
                        columns.Clear();foreach(var field in kept)columns.Add(field.key,field);
                        visible=mapping.ToDictionary(item=>item.Key,item=>item.Value.Where(i=>keys.Contains(layouts[item.Key].Fields[i][0])).ToArray());
                    }
                }

                if (columnsOnly) yield break;
                var quality = query.Selection("quality");
                if(parameters)
                {
                    var display=query.CompactRows?columns.Values.OrderBy(item=>item.code,StringComparer.Ordinal)
                        .Select((item,i)=>new{item.key,i}).ToDictionary(item=>item.key,item=>item.i,StringComparer.Ordinal):null;
                    long[] payloadLayouts=quality.Values.Length==0&&visible.Values.Any(indices=>indices.Length==0)
                        ?visible.Where(item=>item.Value.Length!=0).Select(item=>item.Key).ToArray():null;
                    int batch=unlimited?512:Math.Min(512,Math.Max(32,query.Size+1));
                    int countParameters=0;
                    foreach(var frame in ParameterFrames(database,query,cursor,mapping.Keys,layouts.Count,payloadLayouts,batch))
                    {
                        if(check!=null)check();
                        var hit=ParameterHit(frame,layouts[frame.Layout],mapping[frame.Layout],visible[frame.Layout],quality,display);
                        if(hit==null)continue;
                        yield return hit;
                        if(!unlimited&&++countParameters>query.Size)yield break;
                    }
                    yield break;
                }
                long lower = query.AllTime ? 0 : TimeBound(query.Start);
                long upper = query.AllTime ? DateTime.MaxValue.Ticks : TimeBound(query.End);
                var args = new List<string> { SqlNumber(Math.Max(lower, cursor.Ticks)), SqlNumber(upper),
                    SqlNumber(Math.Max(lower, cursor.Ticks)), SqlNumber(lower > cursor.Ticks ? 0 : cursor.Id) };
                string sql = "SELECT " + Fields(type) + " FROM " + Schema + Table(type) +
                    " WHERE ticks BETWEEN $1 AND $2 AND (ticks,id) > ($3,$4)";
                if (!parameters) sql += MatchList(args, query.Selection("destination"), "destination");
                if (type == "packets") sql += MatchList(args, query.Selection("status"), "status");
                if (type == "packets" && packet.IsList) sql += MatchList(args, packet, "packet_key");
                var wanted = query.Selection("command");
                if(type=="commands"&&wanted.IsList&&wanted.Values.Length>0)
                {
                    args.Add(wanted.Json);
                    string codes="ARRAY(SELECT pg_catalog.jsonb_array_elements_text($"+SqlNumber(args.Count)+"::jsonb))";
                    sql+=" AND (COALESCE(codes,'[]')::jsonb ?| "+codes+" OR COALESCE(names,'[]')::jsonb ?| "+codes+")";
                }
                sql += " ORDER BY ticks,id LIMIT ";

                int count = 0;
                int batchSize = unlimited ? 256 : Math.Min(256, Math.Max(32, query.Size + 1));
                while (unlimited || count <= query.Size)
                {
                    if (check != null) check();
                    var records = database.Query(sql + SqlNumber(batchSize), args.ToArray());
                    foreach (var record in records)
                    {
                        if (check != null) check();
                        args[2] = record["ticks"]; args[3] = record["id"];
                        Dictionary<string, object> row;
                        if (type == "packets")
                        {
                            if (!Includes(packet, record["packet_key"], record["packet_name"], true)) continue;
                            row = PacketRow(record);
                        }
                        else
                        {
                            var codes = HistoryJson.Decode<string[]>(record["codes"]);
                            var names = HistoryJson.Decode<string[]>(record["names"]);
                            if (wanted.Values.Length > 0 && !codes.Concat(names).Any(code => Includes(wanted, code, allowContains:true))) continue;
                            row = CommandRow(record, codes, names);
                        }
                        yield return new CompactHistoryHit { Id = Number(record, "id"), Ticks = Number(record, "ticks"), Row = row };
                        if (!unlimited && ++count > query.Size) yield break;
                    }
                    if (records.Count < batchSize) yield break;
                    batchSize = 256;
                }
            }
        }

        internal object Detail(string root, HistoryStorageConfiguration settings, string identifier)
        {
            var parts = identifier.Split('/'); long ticks, id;
            if (parts.Length != 3 || (parts[0] != "packets" && parts[0] != "commands") ||
                !Int64.TryParse(parts[1], out ticks) || ticks <= 0 || ticks > DateTime.MaxValue.Ticks ||
                !Int64.TryParse(parts[2], out id) || id < 1)
                throw new ArgumentException("历史记录编号无效，请重新查询");
            if (!settings.CanQuery) throw new InvalidOperationException("历史数据库未配置");
            string type = parts[0]; bool packet = type == "packets";
            using (var database = OpenReader(root, settings,HistoryPostgresClient.Deadline(8)))
            {
                if (!database.HasTables()) throw new ArgumentException("历史记录不存在");
                var records = database.Query("SELECT " + Fields(type) + (packet ? ",pg_catalog.encode(data,'base64') AS data" : "") + " FROM " + Schema + Table(type) +
                    " WHERE ticks=$1 AND id=$2", SqlNumber(ticks), SqlNumber(id));
                if (records.Count == 0) throw new ArgumentException("历史记录不存在");
                var record = records[0];
                var row = packet ? PacketRow(record) : CommandRow(record, HistoryJson.Decode<string[]>(record["codes"]), HistoryJson.Decode<string[]>(record["names"]));
                string hex = packet ? BitConverter.ToString(Unpack(Convert.FromBase64String(record["data"]))).Replace('-', ' ') : "";
                return new { time = row["time"], eventTimeSource = row["eventTimeSource"], sppHex = hex, udpHex = "", recordJson = HistoryJson.Encode(row) };
            }
        }

        internal void Choices(string root, HistoryStorageConfiguration settings, Dictionary<string, Dictionary<string, CompactHistoryChoice>> options)
        {
            if (!settings.CanQuery) return;
            using (var database = OpenReader(root, settings,HistoryPostgresClient.Deadline(10)))
            {
                if (!database.HasTables()) return;
                foreach (var row in database.Query("SELECT kind,value,label FROM " + Schema + "choices WHERE kind<>'sources'"))
                    AddChoice(options, row["kind"], new CompactHistoryChoice { value = row["value"], label = row["label"], name = row["label"] });
                foreach (var layout in ReadLayouts(database).Values)
                {
                    AddChoice(options,"parameterPackets",new CompactHistoryChoice{value=layout.PacketId,label=layout.PacketName,name=layout.PacketName});
                    foreach (var field in layout.Fields)
                    {
                        string stream=Stream(field[0]);
                        var choice=new CompactHistoryChoice { value=field[0],code=field[0],name=field[1],label=field[0]+" "+field[1],
                            @namespace=stream,unit=field[2],packetId=layout.PacketId,packetName=layout.PacketName };
                        AddChoice(options,"parameters",choice);
                        AddChoice(options,"parameterLocations",choice,layout.PacketId+"\n"+field[0]);
                        if(stream.Length>0)AddChoice(options,"namespaces",new CompactHistoryChoice{value=stream,label=stream});
                    }
                }
            }
        }
        private static void AddChoice(Dictionary<string,Dictionary<string,CompactHistoryChoice>> options,string category,CompactHistoryChoice choice,string key=null)
        {
            Dictionary<string,CompactHistoryChoice> values;
            if(!options.TryGetValue(category,out values))options.Add(category,values=new Dictionary<string,CompactHistoryChoice>(StringComparer.Ordinal));
            values[key??choice.value]=choice;
        }

    }
}
