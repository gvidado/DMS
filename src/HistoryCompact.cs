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
        internal int Root;
        internal string Encode(HistoryQuery query)
        {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(HistoryJson.Encode(new[]{
                query.Fingerprint()+"/local", Ticks.ToString(CultureInfo.InvariantCulture),
                Root.ToString(CultureInfo.InvariantCulture), Id.ToString(CultureInfo.InvariantCulture),
                "", "", "", query.Start, query.End
            })));
        }
        internal static CompactHistoryCursor Decode(HistoryQuery query)
        {
            if (query.Cursor.Length == 0) return new CompactHistoryCursor { Root=-1 };
            var parts=HistoryJson.Decode<string[]>(Encoding.UTF8.GetString(Convert.FromBase64String(query.Cursor)));
            long ticks,id; int root;
            if (parts[0]!=query.Fingerprint()+"/local" || !Int64.TryParse(parts[1],out ticks) ||
                !Int32.TryParse(parts[2],out root) || !Int64.TryParse(parts[3],out id) || ticks<0 || root<0 || id<1)
                throw new ArgumentException("分页已过期，请重新查询");
            return new CompactHistoryCursor{Ticks=ticks,Root=root,Id=id};
        }
    }

    internal sealed class CompactHistoryHit
    {
        internal long Ticks, Id;
        internal int Root;
        internal Dictionary<string, object> Row;
    }

    internal sealed class CompactHistoryChoice
    {
        public string value, label, name, code, @namespace, unit;
    }

    internal sealed class CompactHistoryStore : IDisposable
    {
        internal const string Filename="history.sqlite3";
        private string writerPath;
        private HistorySqlite writer;
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Parameter[],Layout> layouts =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Parameter[],Layout>();
        private readonly HashSet<string> knownChoices=new HashSet<string>(StringComparer.Ordinal);

        private sealed class Layout { internal string Path; internal long Id; }
        internal void ValidateDirectory(string directory)
        {
            string path=Path.Combine(directory,Filename);
            if(File.Exists(path))using(var database=new HistorySqlite(path,false))
            {
                using(var statement=database.Prepare("PRAGMA user_version"))
                    if(!statement.Read() || statement.Number(0)!=1)throw new IOException("轻量历史库格式不受支持");
            }
        }
        private void OpenWriter(string directory)
        {
            string path=Path.Combine(directory,Filename);
            if(writer!=null&&String.Equals(writerPath,path,StringComparison.OrdinalIgnoreCase))return;
            Dispose();
            Directory.CreateDirectory(directory);
            writer=new HistorySqlite(path,true);
            try
            {
                using(var version=writer.Prepare("PRAGMA user_version"))
                {
                    if(!version.Read()||version.Number(0)>1)throw new IOException("轻量历史库格式不受支持");
                }
                writer.Execute("PRAGMA journal_mode=WAL");
                writer.Execute("PRAGMA synchronous=FULL");
                writer.Execute("PRAGMA wal_autocheckpoint=200");
                writer.Execute("BEGIN IMMEDIATE");
                writer.Execute("CREATE TABLE IF NOT EXISTS layouts(id INTEGER PRIMARY KEY, hash TEXT UNIQUE NOT NULL, fields BLOB NOT NULL)");
                writer.Execute("CREATE TABLE IF NOT EXISTS parameters(id INTEGER PRIMARY KEY, ticks INTEGER NOT NULL, source TEXT NOT NULL, layout INTEGER NOT NULL, data BLOB NOT NULL)");
                writer.Execute("CREATE TABLE IF NOT EXISTS packets(id INTEGER PRIMARY KEY, ticks INTEGER NOT NULL, source TEXT NOT NULL, source_port INTEGER, destination TEXT, destination_port INTEGER, packet_key TEXT, packet_name TEXT, outer_source INTEGER, apid INTEGER, sequence INTEGER, status TEXT, data BLOB NOT NULL)");
                writer.Execute("CREATE TABLE IF NOT EXISTS commands(id INTEGER PRIMARY KEY, ticks INTEGER NOT NULL, source TEXT NOT NULL, source_port INTEGER, destination TEXT, destination_port INTEGER, codes TEXT, names TEXT, length INTEGER)");
                writer.Execute("CREATE TABLE IF NOT EXISTS choices(kind TEXT, value TEXT, label TEXT, PRIMARY KEY(kind,value)) WITHOUT ROWID");
                foreach(string table in new[]{"parameters","packets","commands"})
                    writer.Execute("CREATE INDEX IF NOT EXISTS "+table+"_time ON "+table+"(ticks)");
                writer.Execute("PRAGMA user_version=1");
                writer.Execute("COMMIT");
                writerPath=path;
            }
            catch { Dispose(); throw; }
        }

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

        private long LayoutId(Parameter[] fields,HistorySqlite.Statement add,HistorySqlite.Statement find,
            Dictionary<Parameter[],long> newLayouts)
        {
            Layout cached;
            if(layouts.TryGetValue(fields,out cached)&&cached.Path==writerPath)return cached.Id;
            long found;
            if(newLayouts.TryGetValue(fields,out found))return found;
            var definition=fields.Select(field=>new[]{field.Reference,field.Name??"",field.Unit??""}).ToArray();
            var data=Encoding.UTF8.GetBytes(HistoryJson.Encode(definition));
            string hash=HistoryText.Hash(data);
            add.Set(1,hash);add.Set(2,Pack(data));add.Insert();
            find.Set(1,hash);
            if(!find.Read())throw new IOException("历史参数定义未保存");
            found=find.Number(0);
            find.Rewind();
            newLayouts.Add(fields,found);
            return found;
        }
        private void Choice(HistorySqlite.Statement statement,HashSet<string> changes,string kind,string value,string label)
        {
            if(String.IsNullOrEmpty(value))return;
            string key=kind+"\n"+value;
            if(knownChoices.Contains(key)||!changes.Add(key))return;
            statement.Set(1,kind);statement.Set(2,value);statement.Set(3,label??value);statement.Insert();
        }

        internal static bool CompletePacket(HistoryRecord record)
        {
            var bytes=record.PayloadBytes;
            return bytes!=null&&bytes.Length>=7&&Protocol.U16(bytes,4)+7==bytes.Length;
        }
        private static long EventTicks(HistoryRecord record)
        {return record.TimeBasis=="PCAP_CAPTURE"?record.ObservedTicks:record.ReceivedTicks;}

        internal bool Append(string directory,List<HistoryRecord> records)
        {
            OpenWriter(directory);
            var newLayouts=new Dictionary<Parameter[],long>();
            var choices=new HashSet<string>(StringComparer.Ordinal);
            writer.Execute("BEGIN IMMEDIATE");
            try
            {
                using(var addLayout=writer.Prepare("INSERT OR IGNORE INTO layouts(hash,fields) VALUES(?,?)"))
                using(var findLayout=writer.Prepare("SELECT id FROM layouts WHERE hash=?"))
                using(var addChoice=writer.Prepare("INSERT OR IGNORE INTO choices(kind,value,label) VALUES(?,?,?)"))
                using(var sample=writer.Prepare("INSERT INTO parameters(ticks,source,layout,data) VALUES(?,?,?,?)"))
                using(var packet=writer.Prepare("INSERT INTO packets(ticks,source,source_port,destination,destination_port,packet_key,packet_name,outer_source,apid,sequence,status,data) VALUES(?,?,?,?,?,?,?,?,?,?,?,?)"))
                using(var command=writer.Prepare("INSERT INTO commands(ticks,source,source_port,destination,destination_port,codes,names,length) VALUES(?,?,?,?,?,?,?,?)"))
                {
                    foreach(var record in records)
                    {
                        long ticks=EventTicks(record);
                        Choice(addChoice,choices,"sources",record.SourceIP,record.SourceIP);
                        if(record.Samples!=null&&record.Samples.Length>0)
                        {
                            sample.Set(1,ticks);sample.Set(2,record.SourceIP);
                            sample.Set(3,LayoutId(record.CompactFields,addLayout,findLayout,newLayouts));
                            sample.Set(4,Encode(record.Samples.Select(value=>new[]{value.Value,value.ValueKind,value.Quality}).ToArray()));
                            sample.Insert();
                        }
                        if(CompletePacket(record))
                        {
                            string key=record.PacketId.Length==0?"APID "+record.Apid:record.PacketId;
                            string name=record.PacketName.Length==0?key:record.PacketName;
                            SetEndpoint(packet,record,ticks);
                            packet.Set(6,key);packet.Set(7,name);packet.Set(8,record.OuterSourceId);
                            packet.Set(9,Protocol.U16(record.PayloadBytes,0)&2047);
                            packet.Set(10,Protocol.U16(record.PayloadBytes,2)&16383);
                            packet.Set(11,record.Status);packet.Set(12,Pack(record.PayloadBytes));packet.Insert();
                            Choice(addChoice,choices,"packets",key,name);
                            Choice(addChoice,choices,"statuses",record.Status,record.Status);
                            Choice(addChoice,choices,"destinations",record.DestinationIP,record.DestinationIP);
                        }
                        if(record.Kind=="COMMAND_CAPTURE")
                        {
                            SetEndpoint(command,record,ticks);
                            var codes=record.CompactCommandCodes??new string[0];
                            var names=record.CompactCommandNames??new string[0];
                            command.Set(6,HistoryJson.Encode(codes));command.Set(7,HistoryJson.Encode(names));
                            command.Set(8,record.StoredPayloadLength);command.Insert();
                            foreach(string code in codes)Choice(addChoice,choices,"commands",code,names.Length==0?code:code+" "+String.Join(" / ",names));
                            foreach(string name in names)Choice(addChoice,choices,"commands",name,name);
                            Choice(addChoice,choices,"destinations",record.DestinationIP,record.DestinationIP);
                        }
                    }
                }
                writer.Execute("COMMIT");
            }
            catch
            {
                try { writer.Execute("ROLLBACK"); } catch(IOException) { Dispose(); }
                throw;
            }
            foreach(var entry in newLayouts)
            {
                layouts.Remove(entry.Key);
                layouts.Add(entry.Key,new Layout{Path=writerPath,Id=entry.Value});
            }
            knownChoices.UnionWith(choices);
            return newLayouts.Count>0||choices.Count>0;
        }
        private static void SetEndpoint(HistorySqlite.Statement command,HistoryRecord record,long ticks)
        {
            command.Set(1,ticks);command.Set(2,record.SourceIP);command.Set(3,record.SourcePort);
            command.Set(4,record.DestinationIP);command.Set(5,record.DestinationPort);
        }

        private static string Table(string type)
        {
            switch(type){case "wide":return "parameters";case "packets":return "packets";case "commands":return "commands";
                default:throw new ArgumentException("轻量历史仅支持参数、SPP包和指令查询");}
        }
        private static string Fields(string type)
        {
            switch(type)
            {
                case "wide":return "id,ticks,source,layout";
                case "packets":return "id,ticks,source,source_port,destination,destination_port,packet_key,packet_name,outer_source,apid,sequence,status";
                default:return "id,ticks,source,source_port,destination,destination_port,codes,names,length";
            }
        }
        private static long TimeBound(string value) { return DateTime.Parse(value,CultureInfo.InvariantCulture,DateTimeStyles.AdjustToUniversal).Ticks; }
        private static bool Includes(HistorySelection selection,string value,string name="",bool allowContains=false)
        {
            if(selection.Values.Length==0)return true;
            if(allowContains&&!selection.IsList)
                return (value+" "+name).IndexOf(selection.Values[0],StringComparison.OrdinalIgnoreCase)>=0;
            return selection.Values.Contains(value);
        }
        private static string Stream(string reference)
        {int separator=reference.IndexOf('.');return separator<0?"":reference.Substring(0,separator);}
        private static bool ParameterMatches(HistoryQuery query,string[] definition)
        {return Includes(query.Selection("namespace"),Stream(definition[0]))&&Includes(query.Selection("parameter"),definition[0],definition[1],true);}

        private static Dictionary<long,string[][]> ReadLayouts(HistorySqlite database)
        {
            var definitions=new Dictionary<long,string[][]>();
            using(var statement=database.Prepare("SELECT id,fields FROM layouts"))
                while(statement.Read())definitions.Add(statement.Number(0),Decode<string[][]>(statement.Blob(1)));
            return definitions;
        }
        private static Dictionary<string,object> Row(string type,int root,long id,long ticks,string source)
        {
            return new Dictionary<string,object>
            {
                {"id",type+"/"+root.ToString(CultureInfo.InvariantCulture)+"/"+id.ToString(CultureInfo.InvariantCulture)},
                {"time",BeijingTime.Iso(new DateTime(ticks,DateTimeKind.Utc))},{"eventTicks",ticks.ToString(CultureInfo.InvariantCulture)},
                {"sourceIP",source},{"eventTimeSource","服务器记录时间"}
            };
        }
        private static void SetRowEndpoint(Dictionary<string,object> row,HistorySqlite.Statement statement)
        {
            row["sourcePort"]=statement.Number(3);row["destinationIP"]=statement.Text(4);row["destinationPort"]=statement.Number(5);
        }
        private static Dictionary<string,object> PacketRow(int root,HistorySqlite.Statement statement)
        {
            var row=Row("packets",root,statement.Number(0),statement.Number(1),statement.Text(2));
            SetRowEndpoint(row,statement);
            row["packetId"]=statement.Text(6);row["packet"]=statement.Text(7);row["outerSourceId"]=statement.Number(8);
            row["apid"]=statement.Number(9);row["sequence"]=statement.Number(10);row["status"]=statement.Text(11);
            row["direction"]="RECEIVE";row["kind"]="PACKET";
            return row;
        }
        private static Dictionary<string,object> CommandRow(int root,HistorySqlite.Statement statement,string[] codes,string[] names)
        {
            var row=Row("commands",root,statement.Number(0),statement.Number(1),statement.Text(2));
            SetRowEndpoint(row,statement);
            row["codes"]=codes;row["names"]=names;row["length"]=statement.Number(8);
            row["evidence"]="NPCAP_CAPTURE";row["direction"]="SEND_CAPTURE";row["status"]="OBSERVED";
            return row;
        }
        private static Dictionary<string,object> ParameterRow(int root,HistorySqlite.Statement statement,string[][] definitions,int[] indices,HistoryQuery query)
        {
            var stored=Decode<string[][]>(statement.Blob(4));
            var values=new Dictionary<string,object>(StringComparer.Ordinal);
            foreach(int i in indices)
            {
                if(i>=stored.Length||!Includes(query.Selection("quality"),stored[i][2]))continue;
                values[definitions[i][0]]=new Dictionary<string,object>
                {{"value",stored[i][0]},{"valueKind",stored[i][1]},{"quality",stored[i][2]}};
            }
            if(values.Count==0)return null;
            var row=Row("wide",root,statement.Number(0),statement.Number(1),statement.Text(2));row["values"]=values;return row;
        }

        internal IEnumerable<CompactHistoryHit> Scan(string path,int root,HistoryQuery query,CompactHistoryCursor cursor,
            IDictionary<string,HistoryWideColumn> columns,bool includeColumns,bool unlimited=false,Action check=null)
        {
            if(!File.Exists(path))yield break;
            using(var database=new HistorySqlite(path,false))
            {
                // One consistent view for layout metadata and records committed by the writer.
                database.Execute("BEGIN");
                string type=query.Type;
                bool parameters=type=="wide";
                var layouts=parameters?ReadLayouts(database):null;
                Dictionary<long,int[]> mapping=null;
                if(parameters)
                {
                    mapping=new Dictionary<long,int[]>();
                    foreach(var entry in layouts)
                    {
                        var selected=Enumerable.Range(0,entry.Value.Length).Where(i=>ParameterMatches(query,entry.Value[i])).ToArray();
                        if(selected.Length==0)continue;
                        mapping.Add(entry.Key,selected);
                        if(includeColumns)foreach(int i in selected)
                        {
                            var field=entry.Value[i];
                            columns[field[0]]=new HistoryWideColumn{key=field[0],code=field[0],name=field[1],unit=field[2],label=field[0]+" "+field[1]};
                        }
                    }
                    if(mapping.Count==0)yield break;
                }
                long lower=query.AllTime?0:TimeBound(query.Start);
                long upper=query.AllTime?DateTime.MaxValue.Ticks:TimeBound(query.End);
                string lowerBound=root<cursor.Root?"ticks>?3":root>cursor.Root?"ticks>=?3":"(ticks>?3 OR (ticks=?3 AND id>?4))";
                using(var statement=database.Prepare("SELECT "+Fields(type)+(parameters?",data":"")+" FROM "+Table(type)+
                    " WHERE ticks BETWEEN ?1 AND ?2 AND "+lowerBound+" ORDER BY ticks,id"))
                {
                    statement.Set(1,Math.Max(lower,cursor.Ticks));statement.Set(2,upper);statement.Set(3,cursor.Ticks);
                    if(root==cursor.Root)statement.Set(4,cursor.Id);
                    int count=0;
                    while((unlimited||count<=query.Size)&&statement.Read())
                    {
                        if(check!=null)check();
                        if(!Includes(query.Selection("source"),statement.Text(2)))continue;
                        Dictionary<string,object> row;
                        if(parameters)
                        {
                            long layout=statement.Number(3);int[] indices;
                            if(!mapping.TryGetValue(layout,out indices))continue;
                            row=ParameterRow(root,statement,layouts[layout],indices,query);
                            if(row==null)continue;
                        }
                        else
                        {
                            if(!Includes(query.Selection("destination"),statement.Text(4)))continue;
                            if(type=="packets")
                            {
                                if(!Includes(query.Selection("packet"),statement.Text(6),statement.Text(7),true)||
                                    !Includes(query.Selection("status"),statement.Text(11)))continue;
                                row=PacketRow(root,statement);
                            }
                            else
                            {
                                var codes=HistoryJson.Decode<string[]>(statement.Text(6));
                                var names=HistoryJson.Decode<string[]>(statement.Text(7));
                                var wanted=query.Selection("command");
                                if(wanted.Values.Length>0&&!codes.Concat(names).Any(code=>Includes(wanted,code,allowContains:true)))continue;
                                row=CommandRow(root,statement,codes,names);
                            }
                        }
                        count++;
                        yield return new CompactHistoryHit{Id=statement.Number(0),Ticks=statement.Number(1),Root=root,Row=row};
                    }
                }
            }
        }

        internal object Detail(string[] roots,string identifier)
        {
            var parts=identifier.Split('/');int index;long id;
            if(parts.Length!=3||(parts[0]!="packets"&&parts[0]!="commands")||!Int32.TryParse(parts[1],out index)||
               !Int64.TryParse(parts[2],out id)||index<0||index>=roots.Length||id<1)
                throw new ArgumentException("历史记录编号无效");
            string path=Path.Combine(roots[index],Filename);
            if(!File.Exists(path))throw new ArgumentException("历史记录文件不存在");
            string type=parts[0];bool packet=type=="packets";
            using(var database=new HistorySqlite(path,false))
            using(var statement=database.Prepare("SELECT "+Fields(type)+(packet?",data":"")+" FROM "+Table(type)+" WHERE id=?"))
            {
                statement.Set(1,id);
                if(!statement.Read())throw new ArgumentException("历史记录不存在");
                var row=packet?PacketRow(index,statement):CommandRow(index,statement,HistoryJson.Decode<string[]>(statement.Text(6)),HistoryJson.Decode<string[]>(statement.Text(7)));
                string hex=packet?BitConverter.ToString(Unpack(statement.Blob(12))).Replace('-',' '):"";
                return new{time=row["time"],eventTimeSource=row["eventTimeSource"],sppHex=hex,udpHex="",recordJson=HistoryJson.Encode(row)};
            }
        }

        internal void Choices(string path,Dictionary<string,Dictionary<string,CompactHistoryChoice>> options)
        {
            if(!File.Exists(path))return;
            using(var database=new HistorySqlite(path,false))
            using(var statement=database.Prepare("SELECT kind,value,label FROM choices"))
            {
                while(statement.Read())
                {
                    string category=statement.Text(0), value=statement.Text(1), label=statement.Text(2);
                    AddChoice(options,category,new CompactHistoryChoice{value=value,label=label,name=label});
                }
                foreach(var group in ReadLayouts(database).Values)
                    foreach(var field in group)
                    {
                        string stream=Stream(field[0]);
                        AddChoice(options,"parameters",new CompactHistoryChoice{value=field[0],code=field[0],name=field[1],label=field[0]+" "+field[1],@namespace=stream,unit=field[2]});
                        if(stream.Length>0)AddChoice(options,"namespaces",new CompactHistoryChoice{value=stream,label=stream});
                    }
            }
        }
        private static void AddChoice(Dictionary<string,Dictionary<string,CompactHistoryChoice>> options,string category,CompactHistoryChoice choice)
        {
            Dictionary<string,CompactHistoryChoice> values;
            if(!options.TryGetValue(category,out values))options.Add(category,values=new Dictionary<string,CompactHistoryChoice>(StringComparer.Ordinal));
            values[choice.value]=choice;
        }

        public void Dispose()
        {
            if(writer!=null){writer.Dispose();writer=null;}
            writerPath=null;knownChoices.Clear();
        }
    }
}
