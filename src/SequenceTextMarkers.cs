using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace TelemetryMonitor
{
    public sealed partial class Monitor
    {
        private const string SequenceMarkPattern=@"T(?:0|[1-9][0-9]*)";

        private static readonly Regex SequenceExpectedPattern=new Regex(
            @"^("+SequenceMarkPattern+@"|F)\s*[:：]\s*(.+)$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);

        private static string NormalizeSequenceExpected(string text)
        {
            text=(text??"").Trim();
            var match=SequenceExpectedPattern.Match(text);
            return match.Success?match.Groups[1].Value.ToUpperInvariant()+":"+match.Groups[2].Value.Trim():text;
        }

        private static bool IsSequenceMark(string text)
        {return Regex.IsMatch(text??"","^"+SequenceMarkPattern+"$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);}

        private static void CompileSequenceTiming(SequenceStep step,string mode,HashSet<string> marksSeen,List<string> warnings,string prefix)
        {
            var row=step.Row;bool text=row.Keyword=="TEXT";
            if(row.Expected.Length==0)step.Delay=!text&&mode=="execute"?SequenceExpectedDefault:0;
            else
            {
                var timing=SequenceExpectedPattern.Match(row.Expected);
                string anchor=timing.Success?timing.Groups[1].Value.ToUpperInvariant():"";
                step.FromStart=anchor=="F";
                step.TimeAnchor=step.FromStart?"":anchor;
                step.Delay=SequenceSeconds(timing.Success?timing.Groups[2].Value:row.Expected);
                if(step.TimeAnchor.Length>0&&!marksSeen.Contains(step.TimeAnchor))
                    throw new ArgumentException(step.TimeAnchor+"引用之前必须有一行成功建立"+step.TimeAnchor+"，不能自引用或前向引用");
                if(!text&&mode=="execute"&&step.TimeAnchor.Length==0&&!step.FromStart&&step.Delay<SequenceMinimumInterval)
                {step.Delay=SequenceMinimumInterval;warnings.Add(prefix+"相对期望时间小于0.2秒，按0.2秒执行");}
            }
            if(row.Mark.Length>0)
            {
                row.Mark=row.Mark.ToUpperInvariant();
                if(!IsSequenceMark(row.Mark))throw new ArgumentException("标志须填写T0、T1、T2等");
                if(step.Inside)throw new ArgumentException(row.Mark+"请在串行或PAR/CHANGE边界行建立，不能在并行段内建立");
                if(!marksSeen.Add(row.Mark))throw new ArgumentException("同一序列不能重复定义"+row.Mark);
            }
        }
        private void CompleteSequenceText(SequenceStepRun row)
        {
            if(row.Terminal)return;
            // Only untimed trailing notes after a terminal CALL enter without normal scheduling.
            if(!row.Begun)
            {
                row.Activated=row.Begun=true;row.ActivatedAt=row.StartTime=SequenceNow;row.Actual=row.StartTime;
                row.Planned=row.StartTime;row.Delay=0;row.StartedAt=BeijingTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
            }
            SequenceComplete(row);
        }
    }
}
