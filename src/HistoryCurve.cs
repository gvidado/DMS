using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;

namespace TelemetryMonitor
{
    internal sealed class HistoryCurveSample
    {
        internal long Ticks;
        internal double Value;
        internal string Text;
    }

    internal sealed class HistoryCurvePoint
    {
        public double x,y;
        public string xValue,yValue;
        internal long Order,Ticks,XTicks;
        public string time {get{return BeijingTime.Iso(new DateTime(Ticks,DateTimeKind.Utc));}}
        public string xTime {get{return XTicks==0?null:BeijingTime.Iso(new DateTime(XTicks,DateTimeKind.Utc));}}
    }

    internal sealed class HistoryCurve
    {
        private const int PointLimit=4000, BucketCount=640;
        private const long UnixTicks=621355968000000000;
        private readonly long start,span,tolerance;
        private readonly bool timeAxis;
        private readonly Queue<HistoryCurveSample> waiting=new Queue<HistoryCurveSample>();
        private HistoryCurveSample previousX;
        private List<HistoryCurvePoint> exact=new List<HistoryCurvePoint>();
        private readonly HistoryCurvePoint[][] buckets=new HistoryCurvePoint[BucketCount][];
        internal long YCount,Matched;
        internal double XMinimum=Double.PositiveInfinity,XMaximum=Double.NegativeInfinity;
        internal double YMinimum=Double.PositiveInfinity,YMaximum=Double.NegativeInfinity;

        internal HistoryCurve(long start,long end,bool timeAxis,int toleranceMs)
        {
            this.start=start;span=Math.Max(end-start,1);this.timeAxis=timeAxis;
            tolerance=toleranceMs*TimeSpan.TicksPerMillisecond;
        }

        private void Point(HistoryCurveSample x,HistoryCurveSample y)
        {
            double horizontal=timeAxis?(y.Ticks-UnixTicks)/(double)TimeSpan.TicksPerMillisecond:x.Value;
            var point=new HistoryCurvePoint
            {
                x=horizontal,y=y.Value,Order=++Matched,Ticks=y.Ticks,
                XTicks=timeAxis?0:x.Ticks,xValue=timeAxis?null:x.Text,yValue=y.Text
            };
            XMinimum=Math.Min(XMinimum,horizontal);XMaximum=Math.Max(XMaximum,horizontal);
            YMinimum=Math.Min(YMinimum,y.Value);YMaximum=Math.Max(YMaximum,y.Value);
            if(exact!=null)
            {
                exact.Add(point);
                if(exact.Count>PointLimit)exact=null;
            }
            int index=Math.Min(BucketCount-1,Math.Max(0,(int)((y.Ticks-start)*(double)BucketCount/span)));
            var bucket=buckets[index];
            if(bucket==null){buckets[index]=new[]{point,point,point,point,point,point};return;}
            bucket[1]=point;
            if(point.x<bucket[2].x)bucket[2]=point;
            if(point.x>bucket[3].x)bucket[3]=point;
            if(point.y<bucket[4].y)bucket[4]=point;
            if(point.y>bucket[5].y)bucket[5]=point;
        }

        private void Emit(HistoryCurveSample y,HistoryCurveSample next)
        {
            var nearest=previousX;
            long left=nearest==null?Int64.MaxValue:y.Ticks-nearest.Ticks;
            long right=next==null?Int64.MaxValue:next.Ticks-y.Ticks;
            if(right<left)nearest=next;
            if(nearest!=null&&Math.Min(left,right)<=tolerance)Point(nearest,y);
        }

        internal void Add(long ticks,HistoryCurveSample x,HistoryCurveSample y)
        {
            if(y!=null)YCount++;
            if(timeAxis)
            {
                if(y!=null)Point(null,y);
                return;
            }
            while(waiting.Count>0&&ticks-waiting.Peek().Ticks>tolerance)Emit(waiting.Dequeue(),null);
            if(x!=null)
            {
                while(waiting.Count>0)Emit(waiting.Dequeue(),x);
                previousX=x;
            }
            if(y!=null)
            {
                if(x!=null)Point(x,y);
                else waiting.Enqueue(y);
            }
        }

        internal HistoryCurvePoint[] Finish()
        {
            while(waiting.Count>0)Emit(waiting.Dequeue(),null);
            if(exact!=null)return exact.ToArray();
            return buckets.Where(bucket=>bucket!=null).SelectMany(bucket=>bucket).Distinct().OrderBy(point=>point.Order).ToArray();
        }
    }

    internal sealed partial class HistoryStorage
    {
        private static HistoryCurveSample NumericCurveValue(Dictionary<string,object> row,string reference,long ticks,string source)
        {
            if(reference.Length==0||source.Length>0&&Convert.ToString(row["sourceIP"])!=source)return null;
            var values=row["values"] as Dictionary<string,object>;
            if(values==null)return null;
            object value;
            if(!values.TryGetValue(reference,out value))
            {
                // The PostgreSQL wide query qualifies a column with its historical runtime id.
                var matches=values.Where(item=>item.Key.EndsWith("\u001f"+reference,StringComparison.Ordinal)).Take(2).ToArray();
                if(matches.Length!=1)return null;
                value=matches[0].Value;
            }
            var sample=value as Dictionary<string,object>;
            if(sample==null||Convert.ToString(sample["quality"])!="有效")return null;
            string kind=Convert.ToString(sample["valueKind"]),text=Convert.ToString(sample["value"],CultureInfo.InvariantCulture);
            double number;
            if((kind!="integer"&&kind!="number")||!Double.TryParse(text,NumberStyles.Float,CultureInfo.InvariantCulture,out number)||
                Double.IsNaN(number)||Double.IsInfinity(number))return null;
            return new HistoryCurveSample{Ticks=ticks,Value=number,Text=text};
        }

        private IEnumerable<Dictionary<string,object>> CompactCurveRows(HistoryQuery query,Action check)
        {
            var roots=HistoryRoots();
            var readers=new List<IEnumerator<CompactHistoryHit>>();
            try
            {
                for(int i=0;i<roots.Length;i++)
                {
                    var reader=compactHistory.Scan(Path.Combine(roots[i],CompactHistoryStore.Filename),i,query,
                        new CompactHistoryCursor{Root=-1},null,false,unlimited:true,check:check).GetEnumerator();
                    readers.Add(reader);
                }
                var active=readers.Where(reader=>reader.MoveNext()).ToList();
                while(active.Count>0)
                {
                    int first=0;
                    for(int i=1;i<active.Count;i++)
                        if(active[i].Current.Ticks<active[first].Current.Ticks)first=i;
                    var next=active[first];
                    yield return next.Current.Row;
                    if(!next.MoveNext())active.RemoveAt(first);
                }
            }
            finally{foreach(var reader in readers)reader.Dispose();}
        }

        private IEnumerable<Dictionary<string,object>> LegacyCurveRows(HistoryQuery query)
        {
            HistoryStorageConfiguration settings;lock(gate)settings=configuration;
            if(!settings.DatabaseEnabled)throw new InvalidOperationException("旧 PostgreSQL 查询未启用");
            using(var database=new HistoryPostgresClient(root,settings))
            {
                database.Query("BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY");
                do
                {
                    var page=(Dictionary<string,object>)QueryHistoryCore(database,query,false);
                    foreach(var row in (Dictionary<string,object>[])page["rows"])yield return row;
                    query.Cursor=Convert.ToString(page["cursor"]);
                }while(query.Cursor.Length>0);
                database.Query("COMMIT");
            }
        }

        internal object ReadHistoryCurve(HistoryQuery query,string x,string y,string xSource,string ySource,int tolerance)
        {
            if(String.IsNullOrWhiteSpace(query.Start)||String.IsNullOrWhiteSpace(query.End))
                throw new ArgumentException("请指定绘图的开始和结束时间");
            if(String.IsNullOrWhiteSpace(y)||x.Length>200||y.Length>200)
                throw new ArgumentException("请选择有效的坐标轴参数");
            if(tolerance<0||tolerance>60000)throw new ArgumentException("允许时间差应为0至60000毫秒");
            System.Net.IPAddress ip;
            if((xSource.Length>0&&!System.Net.IPAddress.TryParse(xSource,out ip))||
               (ySource.Length>0&&!System.Net.IPAddress.TryParse(ySource,out ip)))throw new ArgumentException("坐标轴来源 IP 无效");
            query.Type="wide";query.AllTime=false;query.Size=500;
            query.Parameter=HistoryJson.Encode(new[]{x,y}.Where(item=>item.Length>0).Distinct().ToArray());
            if(ySource.Length>0&&(x.Length==0||xSource.Length>0))
                query.Source=HistoryJson.Encode(new[]{xSource,ySource}.Where(item=>item.Length>0).Distinct().ToArray());
            query.Validate();
            long start=DateTime.Parse(query.Start,CultureInfo.InvariantCulture,DateTimeStyles.AdjustToUniversal).Ticks;
            long end=DateTime.Parse(query.End,CultureInfo.InvariantCulture,DateTimeStyles.AdjustToUniversal).Ticks;
            var curve=new HistoryCurve(start,end,x.Length==0,tolerance);
            if(!querySlots.WaitOne(0))throw new InvalidOperationException("历史查询较多，请稍后重试");
            try
            {
                var stopwatch=Stopwatch.StartNew();
                Action check=()=>
                {
                    if(stopwatch.Elapsed.TotalSeconds>35)throw new InvalidOperationException("绘图查询用时较长，请缩短时间范围后再试");
                };
                foreach(var row in query.Legacy?LegacyCurveRows(query):CompactCurveRows(query,check))
                {
                    if(query.Legacy)check();
                    long ticks=Int64.Parse(Convert.ToString(row["eventTicks"]),CultureInfo.InvariantCulture);
                    curve.Add(ticks,NumericCurveValue(row,x,ticks,xSource),NumericCurveValue(row,y,ticks,ySource));
                }
                var points=curve.Finish();
                return new{points,matched=curve.Matched,unmatched=curve.YCount-curve.Matched,downsampled=curve.Matched>points.Length,
                    xMinimum=points.Length==0?0:curve.XMinimum,xMaximum=points.Length==0?0:curve.XMaximum,
                    yMinimum=points.Length==0?0:curve.YMinimum,yMaximum=points.Length==0?0:curve.YMaximum};
            }
            finally{querySlots.Release();}
        }
    }
}
