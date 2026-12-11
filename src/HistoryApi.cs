using System.Threading;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;

namespace TelemetryMonitor
{
    public sealed partial class Server
    {
        private HistoryStorage historyStorage;
        private string historyStartupError="";
        private sealed class HistoryExportTicket
        {internal string Username,Format="csv";internal DateTime Created;internal HistoryQuery Query;}
        private readonly object historyExportGate=new object();
        private readonly Dictionary<string,HistoryExportTicket> historyExportTickets=new Dictionary<string,HistoryExportTicket>();
        private readonly object historyRequestGate=new object();
        private readonly Dictionary<string,CancellationTokenSource> historyRequests=new Dictionary<string,CancellationTokenSource>();
        private readonly Dictionary<string,DateTime> cancelledHistoryRequests=new Dictionary<string,DateTime>();

        private static string HistoryRequestKey(Session session,string id)
        {
            Guid parsed;
            if(!Guid.TryParseExact(id,"N",out parsed))throw new ArgumentException("历史请求编号无效");
            return session.Token+parsed.ToString("N");
        }

        private void RunHistoryRequest(Session session,string id,Action<CancellationToken> work)
        {
            if(id.Length==0){work(CancellationToken.None);return;}
            string key=HistoryRequestKey(session,id);
            using(var source=new CancellationTokenSource())
            {
                lock(historyRequestGate)
                {
                    DateTime at;
                    if(cancelledHistoryRequests.TryGetValue(key,out at)&&DateTime.UtcNow-at<TimeSpan.FromMinutes(1))return;
                    if(historyRequests.Count>=32||historyRequests.ContainsKey(key))throw new InvalidOperationException("历史请求较多，请稍后重试");
                    historyRequests.Add(key,source);
                }
                try{work(source.Token);}
                catch(OperationCanceledException){if(!source.IsCancellationRequested)throw;}
                finally{lock(historyRequestGate)historyRequests.Remove(key);}
            }
        }

        private void CancelHistoryRequest(Session session,string id)
        {
            string key=HistoryRequestKey(session,id);
            lock(historyRequestGate)
            {
                CancellationTokenSource source;
                if(historyRequests.TryGetValue(key,out source)){source.Cancel();return;}
                var now=DateTime.UtcNow;
                foreach(var item in cancelledHistoryRequests.Where(item=>now-item.Value>=TimeSpan.FromMinutes(1)).ToArray())
                    cancelledHistoryRequests.Remove(item.Key);
                if(cancelledHistoryRequests.Count>=512)
                    cancelledHistoryRequests.Remove(cancelledHistoryRequests.OrderBy(item=>item.Value).First().Key);
                cancelledHistoryRequests[key]=now;
            }
        }

        private void WriteHistoryStream(HttpListenerContext ctx,HistoryQuery query,CancellationToken token)
        {
            var response=ctx.Response;
            bool started=false;
            Action<object> emit=value=>{
                var bytes=Encoding.UTF8.GetBytes(JsonFile.Encode(value)+"\n");
                if(!started)
                {
                    response.ContentType="application/x-ndjson; charset=utf-8";
                    response.SendChunked=true;started=true;
                }
                // Flush independent rows as they arrive. Browser content decoders can buffer gzip.
                var output=response.OutputStream;
                output.Write(bytes,0,bytes.Length);output.Flush();
            };
            try{historyStorage.StreamHistory(query,token,emit);}
            catch(InvalidOperationException e){if(!started)throw;emit(new{error=e.Message});}
            catch(FormatException){if(!started)throw;emit(new{error="历史参数记录格式无效"});}
        }

        private void InitializeHistoryStorage()
        {
            try { historyStorage=new HistoryStorage(root); }
            catch(Exception error)
            {
                if(!IsHistoryInitializationFailure(error))throw;
                historyStartupError="历史存储初始化失败："+error.Message;
                liveMonitor.Note("error",historyStartupError);
                return;
            }
            liveMonitor.AttachHistory(historyStorage);
            historyStorage.StorageFault+=message=>{try{if(historyStorage.RecordingEnabled)liveMonitor.Stop();liveMonitor.Note("error",message);}catch{}};
        }
        private static bool IsHistoryInitializationFailure(Exception error)
        {return error is IOException || error is UnauthorizedAccessException || error is ArgumentException || error is InvalidOperationException;}
        private HistoryQuery ReadHistoryQuery(HttpListenerRequest request)
        {
            int size,offset,columns;Int32.TryParse(Query(request,"size"),out size);
            Int32.TryParse(Query(request,"columnOffset"),out offset);Int32.TryParse(Query(request,"columnSize"),out columns);
            return new HistoryQuery{Type=String.IsNullOrEmpty(Query(request,"type"))?"wide":Query(request,"type"),Legacy=HistoryTrue(Query(request,"legacy")),AllTime=HistoryTrue(Query(request,"allTime")),Start=Query(request,"start"),End=Query(request,"end"),Experiment=Query(request,"experiment"),Source=Query(request,"source"),Destination=Query(request,"destination"),Direction=Query(request,"direction"),Namespace=Query(request,"namespace"),Parameter=Query(request,"parameter"),Packet=Query(request,"packet"),Command=Query(request,"command"),Status=Query(request,"status"),Session=Query(request,"session"),TimeBasis=Query(request,"timeBasis"),Quality=Query(request,"quality"),Cursor=Query(request,"cursor"),Size=size>0?size:100,ColumnOffset=offset,ColumnSize=columns,CompactRows=HistoryTrue(Query(request,"compactRows"))};
        }
        private static bool HistoryTrue(string value){return String.Equals(value,"true",StringComparison.OrdinalIgnoreCase)||value=="1";}
        private static string HistoryQueryValue(Dictionary<string,object> body,string key)
        {object value;if(!body.TryGetValue(key,out value)||value==null)return "";return value is string?(string)value:value is System.Collections.IEnumerable?HistoryJson.Encode(value):Convert.ToString(value,CultureInfo.InvariantCulture);}
        private HistoryQuery ReadHistoryBody(HttpListenerRequest request)
        {return ReadHistoryBody(Body(request,4*1024*1024));}
        private HistoryQuery ReadHistoryBody(Dictionary<string,object> body)
        {
            int size,offset,columns;Int32.TryParse(HistoryQueryValue(body,"size"),out size);
            Int32.TryParse(HistoryQueryValue(body,"columnOffset"),out offset);Int32.TryParse(HistoryQueryValue(body,"columnSize"),out columns);
            return new HistoryQuery{Type=HistoryQueryValue(body,"type")==""?"wide":HistoryQueryValue(body,"type"),Legacy=HistoryTrue(HistoryQueryValue(body,"legacy")),AllTime=HistoryTrue(HistoryQueryValue(body,"allTime")),Start=HistoryQueryValue(body,"start"),End=HistoryQueryValue(body,"end"),Experiment=HistoryQueryValue(body,"experiment"),Source=HistoryQueryValue(body,"source"),Destination=HistoryQueryValue(body,"destination"),Direction=HistoryQueryValue(body,"direction"),Namespace=HistoryQueryValue(body,"namespace"),Parameter=HistoryQueryValue(body,"parameter"),Packet=HistoryQueryValue(body,"packet"),Command=HistoryQueryValue(body,"command"),Status=HistoryQueryValue(body,"status"),Session=HistoryQueryValue(body,"session"),TimeBasis=HistoryQueryValue(body,"timeBasis"),Quality=HistoryQueryValue(body,"quality"),Cursor=HistoryQueryValue(body,"cursor"),Size=size>0?size:100,ColumnOffset=offset,ColumnSize=columns,CompactRows=HistoryTrue(HistoryQueryValue(body,"compactRows"))};
        }
        private object PrepareHistoryExport(HttpListenerRequest request,Session session)
        {
            var query=ReadHistoryBody(request);query.Cursor="";query.Validate();string ticket=Auth.RandomToken();DateTime now=DateTime.UtcNow;
            string format=query.Type=="wide"?"xlsx":"csv";
            lock(historyExportGate)
            {
                foreach(string key in historyExportTickets.Where(p=>(now-p.Value.Created).TotalMinutes>10).Select(p=>p.Key).ToArray())historyExportTickets.Remove(key);
                foreach(string key in historyExportTickets.Where(p=>p.Value.Username==session.Username).OrderByDescending(p=>p.Value.Created).Skip(15).Select(p=>p.Key).ToArray())historyExportTickets.Remove(key);
                while(historyExportTickets.Count>=64)historyExportTickets.Remove(historyExportTickets.OrderBy(p=>p.Value.Created).First().Key);
                historyExportTickets[ticket]=new HistoryExportTicket{Username=session.Username,Created=now,Query=query.Copy(),Format=format};
            }
            return new{url="/api/history/export."+format+"?ticket="+Uri.EscapeDataString(ticket),expiresInSeconds=600};
        }
        private HistoryQuery ResolveHistoryExport(HttpListenerRequest request,Session session,string format="csv")
        {
            string token=Query(request,"ticket");if(token.Length==0)return ReadHistoryQuery(request);
            lock(historyExportGate){HistoryExportTicket ticket;if(!historyExportTickets.TryGetValue(token,out ticket)||ticket.Username!=session.Username||ticket.Format!=format||(DateTime.UtcNow-ticket.Created).TotalMinutes>10)throw new ArgumentException("导出请求已过期或不属于当前账号，请重新点击导出");return ticket.Query.Copy();}
        }
        // Large history pages and initial trend windows can dwarf a single live update.
        private static void WriteHistoryString(TextWriter writer,string value)
        {
            if(value==null){writer.Write("null");return;}
            for(int i=0;i<value.Length;i++)
            {
                char c=value[i];
                if(c<32 || c=='"' || c=='\\' || Char.IsSurrogate(c) || c=='\u2028' || c=='\u2029')
                {
                    writer.Write(JsonFile.Encode(value));
                    return;
                }
            }
            writer.Write('"');writer.Write(value);writer.Write('"');
        }

        private static void WriteHistoryMatrix(HttpListenerContext ctx,Dictionary<string,object> page,string[][] rows)
        {
            var header=new Dictionary<string,object>(page);
            header.Remove("rows");
            string metadata=JsonFile.Encode(header);
            var response=ctx.Response;
            response.ContentType="application/json; charset=utf-8";
            response.Headers["Vary"]="Accept-Encoding";
            response.SendChunked=true;
            Stream output=response.OutputStream;
            bool gzip=AcceptsGzip(ctx.Request.Headers["Accept-Encoding"]);
            if(gzip)
            {
                response.Headers["Content-Encoding"]="gzip";
                output=new System.IO.Compression.GZipStream(output,System.IO.Compression.CompressionLevel.Fastest,true);
            }
            try
            {
                using(var writer=new StreamWriter(output,new UTF8Encoding(false),32768,true))
                {
                    writer.Write(metadata.Substring(0,metadata.Length-1));
                    writer.Write(",\"rows\":[");
                    for(int row=0;row<rows.Length;row++)
                    {
                        if(row!=0)writer.Write(',');
                        writer.Write('[');
                        var cells=rows[row];
                        for(int i=0;i<cells.Length;i++)
                        {
                            if(i!=0)writer.Write(',');
                            WriteHistoryString(writer,cells[i]);
                        }
                        writer.Write(']');
                    }
                    writer.Write("]}");
                }
            }
            finally{if(gzip)output.Dispose();}
        }

        private static void DataJson(HttpListenerContext ctx,object value)
        {
            var response=ctx.Response;
            var page=value as Dictionary<string,object>;
            object data;
            if(page!=null && page.TryGetValue("rows",out data))
            {
                var rows=data as string[][];
                if(rows!=null && rows.Length>=128){WriteHistoryMatrix(ctx,page,rows);return;}
            }
            var bytes=Encoding.UTF8.GetBytes(JsonFile.Encode(value));
            response.ContentType="application/json; charset=utf-8";
            response.Headers["Vary"]="Accept-Encoding";
            if(bytes.Length>=16384 && AcceptsGzip(ctx.Request.Headers["Accept-Encoding"]))
            {
                response.Headers["Content-Encoding"]="gzip";
                response.SendChunked=true;
                using(var zip=new System.IO.Compression.GZipStream(response.OutputStream,System.IO.Compression.CompressionLevel.Fastest,true))
                    zip.Write(bytes,0,bytes.Length);
            }
            else
            {
                response.ContentLength64=bytes.Length;
                response.OutputStream.Write(bytes,0,bytes.Length);
            }
        }
        private bool HandleHistoryStorage(HttpListenerContext ctx,Session session)
        {
            string path=ctx.Request.Url.AbsolutePath,method=ctx.Request.HttpMethod;if(!path.StartsWith("/api/history/",StringComparison.Ordinal))return false;
            if(historyStorage==null)throw new InvalidOperationException(historyStartupError);
            if(path=="/api/history/status"&&method=="GET"){Json(ctx.Response,historyStorage.Status(),200);return true;}
            if(path=="/api/history/recording"&&method=="POST")
            {
                if(!auth.User(session).Admin){Json(ctx.Response,new{error="仅管理员可启动或停止数据库保存"},403);return true;}
                string action=Text(Body(ctx.Request),"action");
                if(action!="start"&&action!="stop")throw new ArgumentException("请选择启动或停止数据库保存");
                Json(ctx.Response,historyStorage.SetRecording(action=="start"),200);return true;
            }
            if(path=="/api/history/cancel"&&method=="POST")
            {
                CancelHistoryRequest(session,Text(Body(ctx.Request),"requestId"));
                Json(ctx.Response,new{ok=true},200);return true;
            }
            if(path=="/api/history/query"&&method=="GET"){DataJson(ctx,historyStorage.ReadHistory(ReadHistoryQuery(ctx.Request)));return true;}
            if(path=="/api/history/query"&&method=="POST")
            {
                var body=Body(ctx.Request,4*1024*1024);
                var query=ReadHistoryBody(body);
                RunHistoryRequest(session,Text(body,"requestId"),token=>{
                    if(HistoryTrue(HistoryQueryValue(body,"progressive")))WriteHistoryStream(ctx,query,token);
                    else
                    {
                        var result=historyStorage.ReadHistory(query,token);
                        token.ThrowIfCancellationRequested();DataJson(ctx,result);
                    }
                });
                return true;
            }
            if(path=="/api/history/curve"&&method=="POST")
            {
                var body=Body(ctx.Request,4*1024*1024);
                string rawTolerance=HistoryQueryValue(body,"toleranceMs");
                int tolerance=80;
                if(rawTolerance.Length>0&&!Int32.TryParse(rawTolerance,NumberStyles.None,CultureInfo.InvariantCulture,out tolerance))
                    throw new ArgumentException("允许时间差请填写整数毫秒");
                object rawY;
                body.TryGetValue("y",out rawY);
                var collection=rawY as System.Collections.IEnumerable;
                bool single=rawY is string;
                var y=single?new[]{(string)rawY}:collection==null||rawY is System.Collections.IDictionary
                    ?new string[0]:collection.Cast<object>().Select(item=>item as string??"").ToArray();
                RunHistoryRequest(session,Text(body,"requestId"),token=>{
                    var result=historyStorage.ReadHistoryCurve(ReadHistoryBody(body),Text(body,"x").Trim(),y,
                        Text(body,"xSource").Trim(),Text(body,"ySource").Trim(),tolerance,single,token);
                    token.ThrowIfCancellationRequested();DataJson(ctx,result);
                });
                return true;
            }
            if(path=="/api/history/options"&&method=="GET"){Json(ctx.Response,historyStorage.ReadHistoryOptions(Query(ctx.Request,"refresh")=="true",HistoryTrue(Query(ctx.Request,"legacy"))),200);return true;}
            if(path=="/api/history/export-ticket"&&method=="POST"){Json(ctx.Response,PrepareHistoryExport(ctx.Request,session),200);return true;}
            if(path=="/api/history/detail"&&method=="GET"){Json(ctx.Response,historyStorage.ReadHistoryDetail(Query(ctx.Request,"id")),200);return true;}
            if(path=="/api/history/parameters"&&method=="GET"){Json(ctx.Response,historyStorage.QueryParameters(Query(ctx.Request,"q"),Query(ctx.Request,"namespace"),200),200);return true;}
            if(path=="/api/history/export.csv"&&method=="GET")
            {
                var query=ResolveHistoryExport(ctx.Request,session);query.Validate();
                if(!historyStorage.TryStartHistoryExport())throw new InvalidOperationException("正在导出另一份历史记录，请稍后重试");
                try
                {
                    ctx.Response.ContentType="text/csv; charset=utf-8";ctx.Response.SendChunked=true;
                    ctx.Response.Headers["Content-Disposition"]="attachment; filename=history-"+query.Type+".csv";
                    using(var writer=new StreamWriter(ctx.Response.OutputStream,new UTF8Encoding(true),65536,true))historyStorage.ExportSelectedCsv(query,writer);
                }
                catch{ctx.Response.Abort();throw;}
                finally{historyStorage.EndHistoryExport();}
                return true;
            }
            if(path=="/api/history/export.xlsx"&&method=="GET")
            {
                var query=ResolveHistoryExport(ctx.Request,session,"xlsx");query.Type="wide";query.Validate();
                if(!historyStorage.TryStartHistoryExport())throw new InvalidOperationException("正在导出另一份历史记录，请稍后重试");
                try
                {
                    ctx.Response.ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";ctx.Response.SendChunked=true;
                    ctx.Response.Headers["Content-Disposition"]="attachment; filename=parameter-history.xlsx";
                    historyStorage.ExportSelectedWorkbook(query,ctx.Response.OutputStream);
                }
                catch(Exception error){Console.Error.WriteLine("History Excel export: "+error);ctx.Response.Abort();throw;}
                finally{historyStorage.EndHistoryExport();}
                return true;
            }
            if(path=="/api/history/config")
            {
                if(!auth.User(session).Admin){Json(ctx.Response,new{error="历史存储配置仅管理员可修改和查看"},403);return true;}
                if(method=="GET")
                {var value=historyStorage.Configuration;Json(ctx.Response,new{value.Revision,value.ArchiveDirectory,value.Host,value.Port,value.Database,value.Username,value.DatabaseEnabled,ArchiveEnabled=value.RecordingEnabled,value.FlushMilliseconds,hasPassword=value.EncryptedPassword.Length>0,recommendedDirectory=@"D:\TelemetryHistory",permanent=true},200);return true;}
                var body=Body(ctx.Request);object input;if(!body.TryGetValue("configuration",out input))throw new ArgumentException("缺少历史存储配置");var settings=HistoryJson.Decode<HistoryStorageConfiguration>(HistoryJson.Encode(input));
                if(Text(body,"revision")!=historyStorage.Configuration.Revision)throw new InvalidOperationException("历史存储配置已被其他用户修改，请重新载入");
                string password=body.ContainsKey("password")?Text(body,"password"):null;
                bool monitoring;
                lock(configurationEditGate)lock(commandGate)
                {
                    monitoring=liveMonitor.ConfigurationMonitoringActive;
                    historyStorage.SaveConfiguration(settings,password,monitoring,Text(body,"revision"));
                }
                Json(ctx.Response,new{ok=true,pending=monitoring},200);return true;
            }
            if(path=="/api/history/test"&&method=="POST")
            {
                if(!auth.User(session).Admin){Json(ctx.Response,new{error="仅管理员可测试数据库连接"},403);return true;}var settings=historyStorage.Configuration;
                Json(ctx.Response,historyStorage.TestPostgresConnection(settings),200);return true;
            }
            throw new ArgumentException("历史查询接口不存在");
        }
    }
}
