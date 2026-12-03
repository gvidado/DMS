using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TelemetryMonitor
{
    internal sealed partial class HistoryStorage
    {
        private readonly CompactHistoryStore compactHistory=new CompactHistoryStore();
        private readonly object compactOptionsGate=new object();
        private volatile CompactOptionsSnapshot compactOptions;
        private readonly System.Threading.Semaphore historyExportSlots=new System.Threading.Semaphore(1,1);
        private sealed class CompactOptionsSnapshot
        {
            internal Dictionary<string,CompactHistoryChoice[]> Choices;
            internal string Revision;
            internal long Generation,At;
        }

        internal bool TryStartHistoryExport(){return historyExportSlots.WaitOne(0);}
        internal void EndHistoryExport(){historyExportSlots.Release();}

        private object QueryCompact(HistoryStorageConfiguration settings, HistoryQuery query, bool includeColumns)
        {
            var cursor=CompactHistoryCursor.Decode(query);
            var columns=new Dictionary<string,HistoryWideColumn>(StringComparer.Ordinal);
            HistoryColumnWindow window=null;
            if(query.Type=="wide"&&query.ColumnSize>0)
                window=new HistoryColumnWindow{Offset=query.ColumnOffset,Size=Math.Min(64,query.ColumnSize)};
            var hits=compactHistory.Scan(root,settings,query,cursor,columns,includeColumns,window:window).ToArray();
            var page=hits.Take(query.Size).ToArray();
            string next="";
            if(hits.Length>page.Length)
            {
                var last=page[page.Length-1];
                next=new CompactHistoryCursor{Ticks=last.Ticks,Id=last.Id}.Encode(query);
            }
            var result=HistoryTimeMetadata();
            result["type"]=query.Type;
            if(query.CompactRows)
            {
                result["rowFormat"]="cells";
                result["rows"]=page.Select(hit=>hit.Cells).ToArray();
            }
            else result["rows"]=page.Select(hit=>hit.Row).ToArray();
            result["cursor"]=next;
            result["hasMore"]=next.Length>0;
            result["columns"]=columns.Values.OrderBy(field=>field.code,StringComparer.Ordinal).ToArray();
            result["columnTotal"]=window==null?columns.Count:window.Total;
            result["columnOffset"]=window==null?0:window.Offset;
            return result;
        }

        internal object ReadHistory(HistoryQuery query)
        {
            if(query.Legacy)return QueryHistory(query);
            query.Validate();
            if(!new[]{"wide","packets","commands"}.Contains(query.Type))
                throw new ArgumentException("请选择参数历史、SPP包或指令历史");
            if(!querySlots.WaitOne(0))throw new InvalidOperationException("历史查询较多，请稍后重试");
            try {return QueryCompact(ActiveHistorySettings,query,true);}
            finally{querySlots.Release();}
        }

        internal object ReadHistoryDetail(string identifier)
        {
            if(!identifier.Contains("/"))return HistoryDetail(identifier);
            if(!querySlots.WaitOne(0))throw new InvalidOperationException("历史查询较多，请稍后重试");
            try{return compactHistory.Detail(root,ActiveHistorySettings,identifier);}
            finally{querySlots.Release();}
        }

        internal object ReadHistoryOptions(bool refresh,bool legacy)
        {
            if(legacy)return QueryHistoryOptions(refresh);
            var settings=ActiveHistorySettings;
            long generation=System.Threading.Interlocked.Read(ref historyDefinitionGeneration),now=System.Diagnostics.Stopwatch.GetTimestamp();
            var snapshot=compactOptions;
            bool refreshNeeded=refresh||snapshot==null||snapshot.Revision!=settings.Revision||snapshot.Generation!=generation||
                now-snapshot.At>=30L*System.Diagnostics.Stopwatch.Frequency;
            if(refreshNeeded&&System.Threading.Monitor.TryEnter(compactOptionsGate))
            {
                try
                {
                    var options=new Dictionary<string,Dictionary<string,CompactHistoryChoice>>(StringComparer.Ordinal);
                    compactHistory.Choices(root,settings,options);
                    snapshot=new CompactOptionsSnapshot
                    {
                        Choices=options.ToDictionary(category=>category.Key,
                            category=>category.Value.Values.OrderBy(choice=>choice.label,StringComparer.Ordinal).ToArray()),
                        Revision=settings.Revision,Generation=generation,At=System.Diagnostics.Stopwatch.GetTimestamp()
                    };
                    compactOptions=snapshot;
                }
                finally{System.Threading.Monitor.Exit(compactOptionsGate);}
            }
            if(snapshot==null||snapshot.Revision!=settings.Revision)
                throw new InvalidOperationException("筛选选项正在加载，请稍后重试");
            var result=HistoryTimeMetadata();
            foreach(var category in snapshot.Choices)result[category.Key]=category.Value;
            result["enabled"]=true;
            result["definitionGeneration"]=snapshot.Generation;
            return result;
        }

        private void CompactExportRows(HistoryStorageConfiguration settings, HistoryQuery query, Action<Dictionary<string,object>> consume)
        {
            foreach(var hit in compactHistory.Scan(root,settings,query,new CompactHistoryCursor(),null,false,unlimited:true))
                consume(hit.Row);
        }

        // Export is bounded by the time when the request was made, even with collection active.
        private static void SetCompactExportRange(HistoryQuery query)
        {
            query.Cursor="";
            if(query.AllTime)
            {
                query.AllTime=false;
                query.Start="0001-01-01T00:00:00Z";
                query.End=HistoryText.Utc(DateTime.UtcNow);
            }
            query.Validate();
        }

        internal void ExportSelectedWorkbook(HistoryQuery query,Stream output)
        {
            if(query.Legacy){ExportHistoryWorkbook(query,output);return;}
            query.Type="wide";SetCompactExportRange(query);
            var settings=ActiveHistorySettings;
            var definitions=new Dictionary<string,HistoryWideColumn>(StringComparer.Ordinal);
            using(var scan=compactHistory.Scan(root,settings,query,new CompactHistoryCursor(),definitions,true,columnsOnly:true).GetEnumerator())
                scan.MoveNext();
            var columns=definitions.Values.OrderBy(field=>field.code,StringComparer.Ordinal).ToArray();
            using(var workbook=new HistoryWorkbookWriter(output))
            {
                int blocks=Math.Max(1,(columns.Length+HistoryWorkbookWriter.ParametersPerSheet-1)/HistoryWorkbookWriter.ParametersPerSheet);
                for(int block=0;block<blocks;block++)
                {
                    workbook.StartColumns(columns.Skip(block*HistoryWorkbookWriter.ParametersPerSheet).Take(HistoryWorkbookWriter.ParametersPerSheet).ToArray());
                    CompactExportRows(settings,query,workbook.Add);
                }
            }
        }

        internal void ExportSelectedCsv(HistoryQuery query,TextWriter output)
        {
            if(query.Legacy){ExportHistory(query,output);return;}
            if(query.Type!="packets"&&query.Type!="commands")throw new ArgumentException("参数历史请导出 Excel");
            SetCompactExportRange(query);
            string[] keys=query.Type=="packets"?new[]{"time","sourcePort","destinationIP","destinationPort","packet","apid","sequence","status"}:
                new[]{"time","sourcePort","destinationIP","destinationPort","codes","names","length"};
            string columns=query.Type=="packets"?"时间,来源端口,目的IP,目的端口,SPP包,APID,帧计数,状态":
                "时间,来源端口,目的IP,目的端口,指令编号,指令名称,报文长度";
            output.WriteLine(columns);
            CompactExportRows(ActiveHistorySettings,query,row=>output.WriteLine(String.Join(",",keys.Select(key=>
            {
                object value=row[key];var array=value as string[];
                return Monitor.CsvCell(array!=null?String.Join(" / ",array):Convert.ToString(value));
            }))));
        }
    }
}
