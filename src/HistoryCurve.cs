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
        internal const int DefaultPointLimit=4000;
        private const long UnixTicks=621355968000000000;
        private readonly long start,span,tolerance;
        private readonly bool timeAxis;
        private readonly int pointLimit;
        private readonly Queue<HistoryCurveSample> waiting=new Queue<HistoryCurveSample>();
        private HistoryCurveSample previousX;
        private List<HistoryCurvePoint> exact=new List<HistoryCurvePoint>();
        private readonly HistoryCurvePoint[][] buckets;
        internal long YCount,Matched;
        internal double XMinimum=Double.PositiveInfinity,XMaximum=Double.NegativeInfinity;
        internal double YMinimum=Double.PositiveInfinity,YMaximum=Double.NegativeInfinity;

        internal HistoryCurve(long start,long end,bool timeAxis,int toleranceMs,int pointLimit=DefaultPointLimit)
        {
            this.start=start;span=Math.Max(end-start,1);this.timeAxis=timeAxis;
            tolerance=toleranceMs*TimeSpan.TicksPerMillisecond;
            this.pointLimit=pointLimit;
            buckets=new HistoryCurvePoint[Math.Max(1,Math.Min(640,pointLimit/6))][];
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
                if(exact.Count>pointLimit)exact=null;
            }
            int index=Math.Min(buckets.Length-1,Math.Max(0,(int)((y.Ticks-start)*(double)buckets.Length/span)));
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

    internal sealed class HistoryCurveSeries
    {
        public string parameter;
        public HistoryCurvePoint[] points;
        public long matched,unmatched;
        public bool downsampled;
        public double xMinimum,xMaximum,yMinimum,yMaximum;

        internal static HistoryCurveSeries Finish(string parameter,HistoryCurve curve)
        {
            var points=curve.Finish();
            return new HistoryCurveSeries
            {
                parameter=parameter,points=points,matched=curve.Matched,unmatched=curve.YCount-curve.Matched,downsampled=curve.Matched>points.Length,
                xMinimum=points.Length==0?0:curve.XMinimum,xMaximum=points.Length==0?0:curve.XMaximum,
                yMinimum=points.Length==0?0:curve.YMinimum,yMaximum=points.Length==0?0:curve.YMaximum
            };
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
            foreach(var hit in compactHistory.Scan(root,ActiveHistorySettings,query,new CompactHistoryCursor(),null,false,unlimited:true,check:check,deadline:HistoryPostgresClient.Deadline(35)))
                yield return hit.Row;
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

        internal object ReadHistoryCurve(HistoryQuery query,string x,string[] y,string xSource,string ySource,int tolerance,bool single)
        {
            if(String.IsNullOrWhiteSpace(query.Start)||String.IsNullOrWhiteSpace(query.End))
                throw new ArgumentException("请指定绘图的开始和结束时间");
            var references=y.Select(value=>value.Trim()).Distinct(StringComparer.Ordinal).ToArray();
            if(references.Length==0||x.Length>200||references.Any(value=>value.Length==0||value.Length>200))
                throw new ArgumentException("请选择有效的坐标轴参数");
            if(tolerance<0||tolerance>60000)throw new ArgumentException("允许时间差应为0至60000毫秒");
            if(!query.Legacy){xSource="";ySource="";}
            System.Net.IPAddress ip;
            if((xSource.Length>0&&!System.Net.IPAddress.TryParse(xSource,out ip))||
               (ySource.Length>0&&!System.Net.IPAddress.TryParse(ySource,out ip)))throw new ArgumentException("坐标轴来源 IP 无效");
            query.Type="wide";query.AllTime=false;query.Size=500;
            query.Parameter=HistoryJson.Encode(references.Concat(new[]{x}).Where(item=>item.Length>0).Distinct().ToArray());
            if(ySource.Length>0&&(x.Length==0||xSource.Length>0))
                query.Source=HistoryJson.Encode(new[]{xSource,ySource}.Where(item=>item.Length>0).Distinct().ToArray());
            query.Validate();
            long start=DateTime.Parse(query.Start,CultureInfo.InvariantCulture,DateTimeStyles.AdjustToUniversal).Ticks;
            long end=DateTime.Parse(query.End,CultureInfo.InvariantCulture,DateTimeStyles.AdjustToUniversal).Ticks;
            if(!querySlots.WaitOne(0))throw new InvalidOperationException("历史查询较多，请稍后重试");
            try
            {
                // Bound the combined display size without removing any selected series.
                int perSeries=Math.Max(6,Math.Min(HistoryCurve.DefaultPointLimit,24000/references.Length));
                var curves=references.ToDictionary(reference=>reference,
                    reference=>new HistoryCurve(start,end,x.Length==0,tolerance,perSeries),StringComparer.Ordinal);
                var stopwatch=Stopwatch.StartNew();
                Action check=()=>
                {
                    if(stopwatch.Elapsed.TotalSeconds>35)throw new InvalidOperationException("绘图查询用时较长，请缩短时间范围后再试");
                };
                foreach(var row in query.Legacy?LegacyCurveRows(query):CompactCurveRows(query,check))
                {
                    if(query.Legacy)check();
                    long ticks=Int64.Parse(Convert.ToString(row["eventTicks"]),CultureInfo.InvariantCulture);
                    var horizontal=NumericCurveValue(row,x,ticks,xSource);
                    if(horizontal==null&&!query.Legacy)
                    {
                        // A time-based row or a row without X only affects the Y values actually present.
                        var values=(Dictionary<string,object>)row["values"];
                        foreach(string reference in values.Keys)
                        {
                            HistoryCurve curve;
                            if(curves.TryGetValue(reference,out curve))
                                curve.Add(ticks,null,NumericCurveValue(row,reference,ticks,ySource));
                        }
                    }
                    else
                        foreach(string reference in references)
                            curves[reference].Add(ticks,horizontal,NumericCurveValue(row,reference,ticks,ySource));
                }
                var series=references.Select(reference=>HistoryCurveSeries.Finish(reference,curves[reference])).ToArray();
                if(single)return series[0];
                var plotted=series.Where(item=>item.points.Length>0).ToArray();
                return new
                {
                    series,matched=series.Sum(item=>item.matched),unmatched=series.Sum(item=>item.unmatched),downsampled=series.Any(item=>item.downsampled),
                    xMinimum=plotted.Length==0?0:plotted.Min(item=>item.xMinimum),xMaximum=plotted.Length==0?0:plotted.Max(item=>item.xMaximum),
                    yMinimum=plotted.Length==0?0:plotted.Min(item=>item.yMinimum),yMaximum=plotted.Length==0?0:plotted.Max(item=>item.yMaximum)
                };
            }
            finally{querySlots.Release();}
        }
    }
}
