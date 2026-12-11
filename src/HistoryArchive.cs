using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace TelemetryMonitor
{
    internal sealed class HistoryLocalState
    {
        public string Installation=Guid.NewGuid().ToString("N"),CurrentExperiment="";
        public List<string> ArchiveRoots=new List<string>();
        public List<HistoryExperiment> Experiments=new List<HistoryExperiment>();
    }
    internal sealed class HistoryRecordingPreference
    {
        public bool? Enabled;
    }
    internal sealed partial class HistoryStorage : IDisposable
    {
        private readonly string root,stateDirectory;
        private readonly object gate=new object(),stateGate=new object(),settingsGate=new object();
        private readonly Queue<HistoryRecord> queue=new Queue<HistoryRecord>();
        private readonly AutoResetEvent wake=new AutoResetEvent(false);
        private readonly Thread archiveThread;
        private volatile HistoryStorageConfiguration configuration;
        private HistoryStorageConfiguration pending;
        private HistoryLocalState local;
        private volatile bool closed;
        private long queuedBytes,queuedRecords,archivedEvents,archivedSegments,lastArchivedOrdinal;
        private string archiveError="",lastArchive="",pendingAt="";
        private readonly string boot=Guid.NewGuid().ToString("N");
        private long ordinal;
        private volatile int recordingOverride=-1;
        private long recordingSince;
        private readonly Semaphore querySlots=new Semaphore(4,4);
        internal event Action<string> StorageFault;
        private const long QueueLimit=128L*1024*1024;
        private const long ArchiveBatchBytes=8L*1024*1024;
        private const int ArchiveBatchRecords=500;
        internal HistoryStorage(string directory)
        {
            root=directory;stateDirectory=Path.Combine(root,"data","history-state");Directory.CreateDirectory(stateDirectory);
            string path=Path.Combine(root,"config","history-storage.json");configuration=File.Exists(path)?JsonFile.Load<HistoryStorageConfiguration>(path):new HistoryStorageConfiguration();configuration.Validate();
            string state=Path.Combine(stateDirectory,"state.json");local=File.Exists(state)?JsonFile.Load<HistoryLocalState>(state):new HistoryLocalState();
            if(File.Exists(RecordingPreferencePath))
            {
                var preference=JsonFile.Load<HistoryRecordingPreference>(RecordingPreferencePath);
                if(preference==null||!preference.Enabled.HasValue)throw new InvalidOperationException("数据库保存启停状态无效");
                recordingOverride=preference.Enabled.Value?1:0;
            }
            string pendingPath=Path.Combine(stateDirectory,"pending-settings.json");if(File.Exists(pendingPath)){pending=JsonFile.Load<HistoryStorageConfiguration>(pendingPath);pending.Validate();ApplyPending(true);}
            archiveThread=new Thread(ArchiveLoop){IsBackground=true,Name="PostgreSQL history writer"};archiveThread.Start();
        }
        private string RecordingPreferencePath { get { return Path.Combine(stateDirectory,"recording.json"); } }
        internal bool RecordingEnabled
        {
            get { var settings=configuration;int mode=recordingOverride;return mode<0?settings.RecordingEnabled:mode>0&&settings.CanQuery; }
        }
        internal HistoryStorageConfiguration Configuration {get{HistoryStorageConfiguration value;lock(gate)value=pending??configuration;return HistoryJson.Decode<HistoryStorageConfiguration>(HistoryJson.Encode(value));}}
        private HistoryStorageConfiguration ActiveHistorySettings { get { return configuration; } }
        internal HistoryRecord Record(string kind,EventStamp stamp)
        {
            return new HistoryRecord{Kind=kind,Boot=boot,TimeBasis=stamp.Basis,
                ObservedTicks=stamp.ObservedUtc.Ticks,ReceivedTicks=stamp.ReceivedUtc.Ticks,MonotonicTicks=stamp.Monotonic,
                Ordinal=Interlocked.Increment(ref ordinal)};
        }
        internal void Enqueue(HistoryRecord record)
        {
            lock(gate)
            {
                if(closed)throw new InvalidOperationException("历史归档正在关闭");
                // A datagram processed after a rapid stop/restart still belongs to its original receive time.
                if(!RecordingEnabled||(record.MonotonicTicks>0&&record.MonotonicTicks<recordingSince))return;
                if(archiveError.Length>0)throw new IOException(archiveError);
                if(queuedBytes>QueueLimit)
                {
                    archiveError="历史归档队列达到保护上限，已停止采集以避免静默丢弃；请检查 PostgreSQL";
                    var handler=StorageFault;
                    if(handler!=null)ThreadPool.QueueUserWorkItem(_=>handler(archiveError));
                    throw new IOException(archiveError);
                }
                long nextBytes=queuedBytes+Math.Max(512,record.EstimatedBytes);
                bool notify=queue.Count==0||queue.Count==ArchiveBatchRecords-1||(queuedBytes<ArchiveBatchBytes&&nextBytes>=ArchiveBatchBytes);
                queue.Enqueue(record);
                queuedBytes=nextBytes;
                queuedRecords++;
                if(notify)wake.Set();
            }
        }
        internal object SetRecording(bool enabled)
        {
            lock(settingsGate)
            {
                if(closed)throw new InvalidOperationException("历史归档正在关闭");
                if(enabled&&!configuration.CanQuery)throw new InvalidOperationException("请先保存 PostgreSQL 连接配置，待生效后启动保存");
                int mode=enabled?1:0;
                if(recordingOverride==mode)return Status();
                if(enabled&&!RecordingEnabled)
                {
                    var server=ReadPostgresConnectionInfo(configuration);
                    if(server["schema_ready"]!="t"&&server["can_create"]!="t")
                        throw new InvalidOperationException("数据库连接正常，当前账号缺少创建历史表所需的权限");
                }
                JsonFile.Save(RecordingPreferencePath,new HistoryRecordingPreference{Enabled=enabled});
                lock(gate)
                {
                    if(enabled&&!RecordingEnabled)recordingSince=Stopwatch.GetTimestamp();
                    recordingOverride=mode;
                }
                wake.Set();
                return Status();
            }
        }
        internal void SaveConfiguration(HistoryStorageConfiguration value,string password,bool monitoring,string expectedRevision)
        {
            value.Validate();
            lock(settingsGate)
            {
                HistoryStorageConfiguration current;
                lock(gate)current=pending??configuration;
                if(expectedRevision!=current.Revision)throw new InvalidOperationException("历史存储配置已被其他用户修改，请重新载入");
                value.EncryptedPassword=password==null?current.EncryptedPassword:HistoryStorageConfiguration.Protect(password);
                value.Revision=Guid.NewGuid().ToString("N");
                value.ArchiveDirectory=current.ArchiveDirectory;
                JsonFile.Save(Path.Combine(stateDirectory,"pending-settings.json"),value);
                lock(gate)
                {
                    pending=value;
                    pendingAt=HistoryText.Utc(DateTime.UtcNow);
                }
                if(!monitoring)ApplyPending(true);
            }
        }
        internal bool ApplyPending(bool allowed)
        {
            if(!allowed)return false;
            lock(settingsGate)
            {
                HistoryStorageConfiguration next;
                lock(gate)next=pending;
                if(next==null)return false;

                JsonFile.Save(Path.Combine(root,"config","history-storage.json"),next);
                lock(gate)
                {
                    configuration=next;
                    pending=null;
                    pendingAt="";
                }
                Interlocked.Increment(ref historyDefinitionGeneration);
                wake.Set();
                File.Delete(Path.Combine(stateDirectory,"pending-settings.json"));
                return true;
            }
        }
        internal object Status()
        {
            lock(gate)
            {
                bool enabled=RecordingEnabled;
                return new{enabled,draining=!enabled&&queue.Count>0,permanent=true,storage="postgresql",
                    databaseEnabled=configuration.CanQuery,pending=pending!=null,pendingAt,
                    queued=queue.Count,queuedBytes,received=queuedRecords,archivedEvents,archivedSegments,lastArchivedOrdinal,lastArchive,archiveError,
                    parameterDefinitionsRevision=Interlocked.Read(ref historyDefinitionGeneration),
                    timing=new{clock="UTC + Stopwatch",monotonicFrequency=System.Diagnostics.Stopwatch.Frequency,boot,accuracyVerified=false,note="时间戳分辨率不等同实际时钟误差；精度需现场校验"}};
            }
        }
        private void ArchiveLoop()
        {
            var records=new List<HistoryRecord>(ArchiveBatchRecords);
            HistoryStorageConfiguration settings;
            long bytes;
            while(TakeArchiveBatch(records,out settings,out bytes))
            {
                while(true)
                {
                    try
                    {
                        if(compactHistory.Append(root,settings,records))
                            Interlocked.Increment(ref historyDefinitionGeneration);
                    }
                    catch(Exception error)
                    {
                        string message="PostgreSQL 历史写入失败，待写入记录仍在队列："+error.Message;
                        bool first;
                        lock(gate){first=archiveError.Length==0;archiveError=message;}
                        if(first&&StorageFault!=null)
                        {
                            var handler=StorageFault;
                            ThreadPool.QueueUserWorkItem(_=>handler(message));
                        }
                        if(closed)return;
                        wake.WaitOne(1000);
                        settings=configuration;
                        continue;
                    }
                    lock(gate)
                    {
                        foreach(var record in records)queue.Dequeue();
                        queuedBytes-=bytes;
                        archivedEvents+=records.Count;
                        archivedSegments++;
                        lastArchivedOrdinal=records[records.Count-1].Ordinal;
                        lastArchive=HistoryText.Utc(DateTime.UtcNow);
                        archiveError="";
                    }
                    break;
                }
                records.Clear();
            }
        }
        private bool TakeArchiveBatch(List<HistoryRecord> records,out HistoryStorageConfiguration settings,out long bytes)
        {
            long deadline=0;
            settings=null;
            bytes=0;
            while(true)
            {
                int waitMilliseconds;
                lock(gate)
                {
                    if(queue.Count==0)
                    {
                        if(closed)return false;
                        waitMilliseconds=configuration.FlushMilliseconds;
                    }
                    else
                    {
                        long now=Stopwatch.GetTimestamp();
                        if(deadline==0)
                        {
                            settings=configuration;
                            deadline=now;
                            if(!closed&&queue.Count<128&&queuedBytes<1024*1024)
                                deadline+=configuration.FlushMilliseconds*Stopwatch.Frequency/1000;
                        }

                        if(closed||!RecordingEnabled||queue.Count>=ArchiveBatchRecords||queuedBytes>=ArchiveBatchBytes||now>=deadline)
                        {
                            long estimated=0;
                            foreach(var record in queue)
                            {
                                if(records.Count>0&&(estimated>ArchiveBatchBytes||records.Count>=ArchiveBatchRecords))break;
                                records.Add(record);
                                estimated+=record.EstimatedBytes;
                                bytes+=Math.Max(512,record.EstimatedBytes);
                            }
                            return true;
                        }
                        waitMilliseconds=(int)Math.Ceiling((deadline-now)*1000.0/Stopwatch.Frequency);
                    }
                }
                wake.WaitOne(waitMilliseconds);
            }
        }
        private HistoryRecord[] ReadSegment(HistoryArchiveSegment segment)
        {
            string full=Path.GetFullPath(segment.File);lock(stateGate)if(!local.ArchiveRoots.Any(p=>full.StartsWith(p.TrimEnd('\\')+"\\",StringComparison.OrdinalIgnoreCase)))throw new InvalidOperationException("历史档案不在已登记目录内");
            using(var input=File.OpenRead(full))using(var sha=System.Security.Cryptography.SHA256.Create())if(BitConverter.ToString(sha.ComputeHash(input)).Replace("-","").ToLowerInvariant()!=segment.Hash)throw new InvalidDataException("历史档案哈希不一致，原文件保留："+segment.File);
            var result=new List<HistoryRecord>();using(var file=File.OpenRead(full))using(var gzip=new GZipStream(file,CompressionMode.Decompress))using(var reader=new StreamReader(gzip,Encoding.UTF8))
            {for(int i=0;i<segment.Count;i++){string line=reader.ReadLine();if(line==null)throw new InvalidDataException("历史档案截断："+segment.File);result.Add(HistoryJson.Decode<HistoryRecord>(line));}var end=HistoryJson.Decode<Dictionary<string,object>>(reader.ReadLine());if(end==null||!end.ContainsKey("end")||Convert.ToInt32(end["end"])!=segment.Count||reader.ReadLine()!=null)throw new InvalidDataException("历史档案结束标记异常："+segment.File);}
            return result.ToArray();
        }
        public void Dispose()
        {
            closed=true;wake.Set();archiveThread.Join();compactHistory.Dispose();lock(gate)if(queue.Count>0)Console.Error.WriteLine("History archive could not flush "+queue.Count+" queued records: "+archiveError);
        }
    }
}
