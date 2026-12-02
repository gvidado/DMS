using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TelemetryMonitor
{
    internal sealed partial class HistoryStorage
    {
        private readonly CompactHistoryStore compactHistory=new CompactHistoryStore();

        private string[] HistoryRoots()
        {lock(stateGate)return local.ArchiveRoots.ToArray();}

        private object QueryCompact(HistoryQuery query,bool includeColumns)
        {
            var cursor=CompactHistoryCursor.Decode(query);
            var roots=HistoryRoots();
            var columns=new Dictionary<string,HistoryWideColumn>(StringComparer.Ordinal);
            var hits=new List<CompactHistoryHit>();
            for(int i=0;i<roots.Length;i++)
                hits.AddRange(compactHistory.Scan(Path.Combine(roots[i],CompactHistoryStore.Filename),i,query,cursor,columns,includeColumns));
            var ordered=hits.OrderBy(hit=>hit.Ticks).ThenBy(hit=>hit.Root).ThenBy(hit=>hit.Id).Take(query.Size+1).ToArray();
            var page=ordered.Take(query.Size).ToArray();
            string next="";
            if(ordered.Length>page.Length)
            {
                var last=page[page.Length-1];
                next=new CompactHistoryCursor{Ticks=last.Ticks,Root=last.Root,Id=last.Id}.Encode(query);
            }
            var result=HistoryTimeMetadata();
            result["type"]=query.Type;
            result["rows"]=page.Select(hit=>hit.Row).ToArray();
            result["cursor"]=next;
            result["hasMore"]=next.Length>0;
            result["columns"]=columns.Values.OrderBy(field=>field.code,StringComparer.Ordinal).ToArray();
            return result;
        }

        internal object ReadHistory(HistoryQuery query)
        {
            if(query.Legacy)return QueryHistory(query);
            query.Validate();
            if(!new[]{"wide","packets","commands"}.Contains(query.Type))
                throw new ArgumentException("请选择参数历史、SPP包或指令历史");
            if(!querySlots.WaitOne(0))throw new InvalidOperationException("历史查询较多，请稍后重试");
            try {return QueryCompact(query,true);}
            finally{querySlots.Release();}
        }

        internal object ReadHistoryDetail(string identifier)
        {
            if(!identifier.Contains("/"))return HistoryDetail(identifier);
            if(!querySlots.WaitOne(0))throw new InvalidOperationException("历史查询较多，请稍后重试");
            try{return compactHistory.Detail(HistoryRoots(),identifier);}
            finally{querySlots.Release();}
        }

        internal object ReadHistoryOptions(bool refresh,bool legacy)
        {
            if(legacy)return QueryHistoryOptions(refresh);
            var options=new Dictionary<string,Dictionary<string,CompactHistoryChoice>>(StringComparer.Ordinal);
            foreach(string root in HistoryRoots())
                compactHistory.Choices(Path.Combine(root,CompactHistoryStore.Filename),options);
            var result=HistoryTimeMetadata();
            foreach(var category in options)
                result[category.Key]=category.Value.Values.OrderBy(choice=>choice.label,StringComparer.Ordinal).ToArray();
            result["enabled"]=true;
            result["definitionGeneration"]=System.Threading.Interlocked.Read(ref historyDefinitionGeneration);
            return result;
        }

        private void CompactPages(HistoryQuery query,Action<Dictionary<string,object>> consume)
        {
            query.Size=500;
            query.Cursor="";
            do
            {
                var page=(Dictionary<string,object>)QueryCompact(query,false);
                foreach(var row in (Dictionary<string,object>[])page["rows"])consume(row);
                query.Cursor=(string)page["cursor"];
            } while(query.Cursor.Length>0);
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
            if(!querySlots.WaitOne(0))throw new InvalidOperationException("历史查询较多，请稍后导出");
            try
            {
                var first=(Dictionary<string,object>)QueryCompact(query,true);
                var columns=(HistoryWideColumn[])first["columns"];
                using(var workbook=new HistoryWorkbookWriter(output))
                {
                    int blocks=Math.Max(1,(columns.Length+HistoryWorkbookWriter.ParametersPerSheet-1)/HistoryWorkbookWriter.ParametersPerSheet);
                    for(int block=0;block<blocks;block++)
                    {
                        workbook.StartColumns(columns.Skip(block*HistoryWorkbookWriter.ParametersPerSheet).Take(HistoryWorkbookWriter.ParametersPerSheet).ToArray());
                        CompactPages(query,workbook.Add);
                    }
                }
            }
            finally {querySlots.Release();}
        }

        internal void ExportSelectedCsv(HistoryQuery query,TextWriter output)
        {
            if(query.Legacy){ExportHistory(query,output);return;}
            if(query.Type!="packets"&&query.Type!="commands")throw new ArgumentException("参数历史请导出 Excel");
            SetCompactExportRange(query);
            if(!querySlots.WaitOne(0))throw new InvalidOperationException("历史查询较多，请稍后导出");
            try
            {
                string[] keys=query.Type=="packets"?new[]{"time","sourceIP","sourcePort","destinationIP","destinationPort","packet","apid","sequence","status"}:
                    new[]{"time","sourceIP","sourcePort","destinationIP","destinationPort","codes","names","length"};
                string columns=query.Type=="packets"?"时间,来源IP,来源端口,目的IP,目的端口,SPP包,APID,帧计数,状态":
                    "时间,来源IP,来源端口,目的IP,目的端口,指令编号,指令名称,报文长度";
                output.WriteLine(columns);
                CompactPages(query,row=>output.WriteLine(String.Join(",",keys.Select(key=>
                {
                    object value=row[key];var array=value as string[];
                    return Monitor.CsvCell(array!=null?String.Join(" / ",array):Convert.ToString(value));
                }))));
            }
            finally{querySlots.Release();}
        }
    }
}
