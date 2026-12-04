using System.Threading;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace TelemetryMonitor
{
    // libpq owns authentication and the PostgreSQL protocol. No database I/O runs on Monitor.Gate.
    internal sealed class HistoryPostgresClient : IDisposable
    {
        private static readonly object LoaderGate=new object();
        private static IntPtr module;
        private IntPtr connection;
        private readonly object cancellationGate=new object();
        private IntPtr cancellation;
        private bool cancellationRequested;
        private const short NormalRead=0x0100,NormalWrite=0x0010;
        [StructLayout(LayoutKind.Sequential)]
        private struct PollSocket
        {
            internal UIntPtr Handle;
            internal short Events,Result;
        }
        [DllImport("ws2_32.dll", ExactSpelling=true)]
        private static extern int WSAPoll(ref PollSocket socket, uint count, int timeoutMs);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]private static extern IntPtr LoadLibraryEx(string file,IntPtr reserved,uint flags);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern IntPtr PQconnectdbParams(IntPtr[] keywords,IntPtr[] values,int expand);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern int PQstatus(IntPtr conn);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern IntPtr PQerrorMessage(IntPtr conn);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern void PQfinish(IntPtr conn);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern IntPtr PQexec(IntPtr conn,IntPtr query);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern IntPtr PQexecParams(IntPtr conn,IntPtr query,int count,IntPtr types,IntPtr[] values,int[] lengths,int[] formats,int resultFormat);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern int PQsendQuery(IntPtr conn,IntPtr query);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern int PQsendQueryParams(IntPtr conn,IntPtr query,int count,IntPtr types,IntPtr[] values,int[] lengths,int[] formats,int resultFormat);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern IntPtr PQgetResult(IntPtr conn);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern int PQsetnonblocking(IntPtr conn,int value);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern int PQsocket(IntPtr conn);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern int PQflush(IntPtr conn);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern int PQconsumeInput(IntPtr conn);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern int PQisBusy(IntPtr conn);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern int PQresultStatus(IntPtr result);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern int PQntuples(IntPtr result);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern int PQnfields(IntPtr result);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern IntPtr PQfname(IntPtr result,int column);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern IntPtr PQgetvalue(IntPtr result,int row,int column);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern int PQgetlength(IntPtr result,int row,int column);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern int PQgetisnull(IntPtr result,int row,int column);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern IntPtr PQresultErrorField(IntPtr result,int field);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern IntPtr PQresultErrorMessage(IntPtr result);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern void PQclear(IntPtr result);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern IntPtr PQcancelCreate(IntPtr conn);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern void PQcancelReset(IntPtr cancel);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern int PQcancelStart(IntPtr cancel);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern int PQcancelPoll(IntPtr cancel);
        [DllImport("libpq.dll",CallingConvention=CallingConvention.Cdecl)]private static extern void PQcancelFinish(IntPtr cancel);
        private static IntPtr Utf8(string value)
        {if(value==null)return IntPtr.Zero;byte[] bytes=Encoding.UTF8.GetBytes(value+"\0");var memory=Marshal.AllocHGlobal(bytes.Length);Marshal.Copy(bytes,0,memory,bytes.Length);return memory;}
        private static string Read(IntPtr value)
        {if(value==IntPtr.Zero)return "";int length=0;while(Marshal.ReadByte(value,length)!=0)length++;byte[] bytes=new byte[length];Marshal.Copy(value,bytes,0,length);return Encoding.UTF8.GetString(bytes);}
        internal HistoryPostgresClient(string root,HistoryStorageConfiguration configuration,bool cancellable=false)
        {
            lock(LoaderGate)if(module==IntPtr.Zero)
            {
                if(IntPtr.Size!=8)throw new InvalidOperationException("历史数据库客户端需要64位Windows进程");
                string path=Path.Combine(root,"native","postgresql","libpq.dll");
                if(!File.Exists(path))throw new InvalidOperationException("缺少离线数据库客户端，请完整覆盖升级包中的native目录");
                module=LoadLibraryEx(path,IntPtr.Zero,0x00000100|0x00001000);if(module==IntPtr.Zero)throw new InvalidOperationException("数据库客户端加载失败："+new Win32Exception(Marshal.GetLastWin32Error()).Message);
            }
            var keys=new[]{"host","port","dbname","user","password","connect_timeout","client_encoding","application_name","options","sslmode"};
            var values=new[]{configuration.Host,configuration.Port.ToString(),configuration.Database,configuration.Username,configuration.Password(),"3","UTF8","TelemetryHistory","-c statement_timeout=15000 -c lock_timeout=3000 -c timezone=UTC -c bytea_output=hex -c client_min_messages=warning","prefer"};
            var allocated=new List<IntPtr>();try
            {
                var k=new IntPtr[keys.Length+1];var v=new IntPtr[keys.Length+1];for(int i=0;i<keys.Length;i++){k[i]=Utf8(keys[i]);v[i]=Utf8(values[i]);allocated.Add(k[i]);allocated.Add(v[i]);}
                connection=PQconnectdbParams(k,v,0);if(connection==IntPtr.Zero||PQstatus(connection)!=0){string message=Read(PQerrorMessage(connection));Dispose();throw new InvalidOperationException("数据库连接失败："+message.Trim());}
                if(cancellable){cancellation=PQcancelCreate(connection);if(cancellation==IntPtr.Zero){Dispose();throw new InvalidOperationException("无法准备历史维护取消连接");}}
            }
            finally{foreach(var p in allocated)Marshal.FreeHGlobal(p);}
        }
        internal List<Dictionary<string,string>> Query(string sql,params string[] arguments)
        { return Execute(sql,arguments); }

        internal static long Deadline(int seconds){return Stopwatch.GetTimestamp()+seconds*Stopwatch.Frequency;}
        private static void CheckDeadline(long deadline)
        {
            if(Stopwatch.GetTimestamp()>=deadline)
                throw new InvalidOperationException("历史数据库读取超时，请缩小查询时间范围或稍后重试");
        }

        internal List<Dictionary<string,string>> QueryRead(string sql,long deadline,params string[] arguments)
        {return Execute(sql,arguments,deadline);}

        internal List<Dictionary<string,string>> QueryRead(string sql,long deadline,CancellationToken token,params string[] arguments)
        {return ExecuteResult(sql,arguments,deadline,0,ReadTextRows,token);}

        internal List<Dictionary<string,string>> Execute(string sql,object[] arguments,long deadline=0)
        { return ExecuteResult(sql, arguments, deadline, 0, ReadTextRows); }

        internal List<CompactDatabaseFrame> QueryFrames(string sql, long deadline, CancellationToken token, params string[] arguments)
        { return ExecuteResult(sql, arguments, deadline, 1, ReadFrames, token); }

        private T ExecuteResult<T>(string sql, object[] arguments, long deadline, int resultFormat, Func<IntPtr,long,T> materialize, CancellationToken token=default(CancellationToken))
        {
            var values=new IntPtr[arguments.Length];IntPtr query=Utf8(sql),result=IntPtr.Zero;
            try
            {
                int[] lengths=null,formats=null;
                for(int i=0;i<arguments.Length;i++)
                {
                    var bytes=arguments[i] as byte[];
                    if(bytes==null){values[i]=Utf8((string)arguments[i]);continue;}
                    if(lengths==null){lengths=new int[arguments.Length];formats=new int[arguments.Length];}
                    lengths[i]=bytes.Length;formats[i]=1;
                    values[i]=Marshal.AllocHGlobal(Math.Max(1,bytes.Length));
                    Marshal.Copy(bytes,0,values[i],bytes.Length);
                }
                if(deadline!=0)
                {
                    token.ThrowIfCancellationRequested();
                    CheckDeadline(deadline);
                    if(PQsetnonblocking(connection,1)!=0||
                        (arguments.Length==0&&resultFormat==0?PQsendQuery(connection,query):PQsendQueryParams(connection,query,arguments.Length,IntPtr.Zero,values,lengths,formats,resultFormat))!=1)
                        throw new InvalidOperationException("历史数据库读取失败："+Read(PQerrorMessage(connection)).Trim());
                    try{result=ReadAvailableResult(deadline,token);}
                    catch(OperationCanceledException)
                    {
                        Cancel(300);
                        throw;
                    }
                }
                else if(cancellation!=IntPtr.Zero)
                {
                    // Publish the command before cancellation can be sent. Waiting for its result
                    // happens outside this lock, so shutdown can cancel a blocked maintenance SQL.
                    lock(cancellationGate)
                    {
                        if(cancellationRequested)throw new OperationCanceledException("历史维护已停止");
                        int sent=arguments.Length==0?PQsendQuery(connection,query):PQsendQueryParams(connection,query,arguments.Length,IntPtr.Zero,values,lengths,formats,0);
                        if(sent!=1)throw new InvalidOperationException("数据库操作失败："+Read(PQerrorMessage(connection)).Trim());
                    }
                    result=PQgetResult(connection);
                }
                else result=arguments.Length==0?PQexec(connection,query):PQexecParams(connection,query,arguments.Length,IntPtr.Zero,values,lengths,formats,0);
                int status=result==IntPtr.Zero?-1:PQresultStatus(result);
                if(status!=1&&status!=2)
                {
                    if(deadline!=0&&result!=IntPtr.Zero)
                    {
                        string code=Read(PQresultErrorField(result,'C'));
                        if(code=="55P03")throw new InvalidOperationException("历史数据库正被其他操作占用，请稍后重试");
                        if(code=="57014")throw new InvalidOperationException("历史数据库读取超时，请缩小查询时间范围或稍后重试");
                    }
                    throw new InvalidOperationException("数据库操作失败："+(result==IntPtr.Zero?Read(PQerrorMessage(connection)):Read(PQresultErrorMessage(result))).Trim());
                }
                return materialize(result,deadline);
            }
            finally{if(result!=IntPtr.Zero){PQclear(result);if(deadline==0&&cancellation!=IntPtr.Zero){IntPtr rest;while((rest=PQgetResult(connection))!=IntPtr.Zero)PQclear(rest);}}Marshal.FreeHGlobal(query);foreach(var p in values)if(p!=IntPtr.Zero)Marshal.FreeHGlobal(p);}
        }
        private static List<Dictionary<string,string>> ReadTextRows(IntPtr result, long deadline)
        {
            int count=PQntuples(result),columns=PQnfields(result);
            var rows=new List<Dictionary<string,string>>(count);var names=new string[columns];
            for(int c=0;c<columns;c++)names[c]=Read(PQfname(result,c));
            byte[] textBuffer=new byte[256];
            for(int r=0;r<count;r++)
            {
                if(deadline!=0&&(r&31)==0)CheckDeadline(deadline);
                var row=new Dictionary<string,string>(columns);
                for(int c=0;c<columns;c++)row[names[c]]=PQgetisnull(result,r,c)!=0?null:ReadValue(result,r,c,ref textBuffer);
                rows.Add(row);
            }
            return rows;
        }
        private static List<CompactDatabaseFrame> ReadFrames(IntPtr result, long deadline)
        {
            int count=PQntuples(result);
            var rows=new List<CompactDatabaseFrame>(count);
            for(int r=0;r<count;r++)
            {
                if((r&31)==0)CheckDeadline(deadline);
                byte[] data=null;
                if(PQgetisnull(result,r,3)==0)
                {
                    data=new byte[PQgetlength(result,r,3)];
                    Marshal.Copy(PQgetvalue(result,r,3),data,0,data.Length);
                }
                rows.Add(new CompactDatabaseFrame { Id=ReadBinaryInt64(result,r,0), Ticks=ReadBinaryInt64(result,r,1),
                    Layout=ReadBinaryInt64(result,r,2), Data=data });
            }
            return rows;
        }
        private static long ReadBinaryInt64(IntPtr result, int row, int column)
        { return System.Net.IPAddress.NetworkToHostOrder(Marshal.ReadInt64(PQgetvalue(result,row,column))); }
        private IntPtr ReadAvailableResult(long deadline,CancellationToken token)
        {
            IntPtr result=IntPtr.Zero;
            int socket=PQsocket(connection);
            var poll=new PollSocket{Handle=new UIntPtr(unchecked((uint)socket))};
            try
            {
                while(true)
                {
                    token.ThrowIfCancellationRequested();
                    CheckDeadline(deadline);
                    int remaining=PQflush(connection);
                    if(remaining<0||PQconsumeInput(connection)!=1)
                        throw new InvalidOperationException("历史数据库连接中断："+Read(PQerrorMessage(connection)).Trim());
                    if(remaining==0&&PQisBusy(connection)==0)
                    {
                        IntPtr next=PQgetResult(connection);
                        if(next==IntPtr.Zero)return result;
                        if(result!=IntPtr.Zero)PQclear(result);
                        result=next;
                        continue;
                    }
                    // A fixed sleep can delay every chunk on Windows even when libpq has
                    // more data to read. Wait for the socket, bounded by the query deadline.
                    long ticksLeft=deadline-Stopwatch.GetTimestamp();
                    if(ticksLeft<=0)continue;
                    int timeout=Math.Max(1,(int)Math.Min(token.CanBeCanceled?40:200,ticksLeft*1000.0/Stopwatch.Frequency));
                    poll.Events=remaining==0?NormalRead:(short)(NormalRead|NormalWrite);
                    if(socket==-1||WSAPoll(ref poll,1,timeout)<0)System.Threading.Thread.Sleep(2);
                }
            }
            catch{if(result!=IntPtr.Zero)PQclear(result);throw;}
        }
        private static string ReadValue(IntPtr result,int row,int column,ref byte[] bytes)
        {
            int length=PQgetlength(result,row,column);
            if(length==0)return "";
            if(bytes.Length<length)bytes=new byte[Math.Max(length,Math.Min(65536,bytes.Length*2))];
            Marshal.Copy(PQgetvalue(result,row,column),bytes,0,length);
            return Encoding.UTF8.GetString(bytes,0,length);
        }
        // Uses a separate libpq cancellation connection. The query's owning thread still
        // performs PQclear/PQfinish after PQexec returns; another thread never frees it.
        internal bool Cancel(int timeoutMilliseconds=2000)
        {
            lock(cancellationGate)
            {
                if(cancellation==IntPtr.Zero)return false;cancellationRequested=true;PQcancelReset(cancellation);if(PQcancelStart(cancellation)==0)return false;
                var elapsed=System.Diagnostics.Stopwatch.StartNew();
                while(elapsed.ElapsedMilliseconds<Math.Max(1,timeoutMilliseconds))
                {
                    int status=PQcancelPoll(cancellation);if(status==3)return true;if(status==0)return false;
                    System.Threading.Thread.Sleep(5);
                }
                // Abandoning a nonblocking cancellation closes only its own connection.
                PQcancelReset(cancellation);return false;
            }
        }
        public void Dispose()
        {
            lock(cancellationGate){if(cancellation!=IntPtr.Zero){PQcancelFinish(cancellation);cancellation=IntPtr.Zero;}if(connection!=IntPtr.Zero){PQfinish(connection);connection=IntPtr.Zero;}}
        }
    }
}
