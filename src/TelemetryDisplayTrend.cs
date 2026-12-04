using System;
using System.Collections.Generic;

namespace TelemetryMonitor
{
    internal sealed class ParameterViewportRequest
    {
        public string[] ids, trends, seed;
        public string cursor;
        public Dictionary<string,string> cursors;
    }

    // Samples are appended in reception order under Monitor.Gate. Revisions allow
    // both the event stream and HTTP polling to resume from the last delivered sample.
    internal sealed class DisplayTrendBuffer
    {
        internal const int Capacity = 1000;
        private readonly double[] values = new double[Capacity];
        private readonly long[] revisions = new long[Capacity];
        private int next, count;
        private long evictedThrough;

        internal void Append(double value, long revision)
        {
            if (count == Capacity) evictedThrough = revisions[next];
            else count++;
            values[next] = value;
            revisions[next] = revision;
            next = (next + 1) % Capacity;
        }

        internal DisplayTrendUpdate Read(string id, long after, bool replace)
        {
            replace |= after < evictedThrough;
            int size = count;
            if (!replace)
            {
                size = 0;
                while (size < count && revisions[(next + Capacity - size - 1) % Capacity] > after) size++;
                if (size == 0) return null;
            }
            var result = new double[size];
            int first = (next + Capacity - size) % Capacity;
            int head = Math.Min(size, Capacity - first);
            Array.Copy(values, first, result, 0, head);
            Array.Copy(values, 0, result, head, size - head);
            return new DisplayTrendUpdate { id = id, replace = replace, values = result };
        }
    }

    internal sealed class DisplayTrendUpdate
    {
        public string id;
        public bool replace;
        public double[] values;
    }

    public sealed partial class Monitor
    {
        private readonly string trendInstance = Guid.NewGuid().ToString("N");
        private HashSet<string> trackedTrendIds = new HashSet<string>();
        internal Func<HashSet<string>> TrendParameters;

        private void RefreshDisplayTrendSelection()
        {
            var enabled = TrendParameters == null ? trackedTrendIds : TrendParameters();
            if (Object.ReferenceEquals(trackedTrendIds, enabled)) return;
            foreach (string id in trackedTrendIds)
            {
                if (enabled.Contains(id)) continue;
                foreach (var stream in engineeringHistory.Values)
                {
                    ParameterHistory history;
                    if (stream.TryGetValue(id, out history)) history.DisplayTrend = null;
                }
            }
            trackedTrendIds = enabled;
        }

        private static bool TryTrendValue(string kind, object value, out double number)
        {
            number = 0;
            if (kind != "integer" && kind != "number" || value == null) return false;
            number = Convert.ToDouble(value);
            return !Double.IsNaN(number) && !Double.IsInfinity(number);
        }

        private static DisplayTrendBuffer EnsureDisplayTrend(ParameterHistory history)
        {
            if (history.DisplayTrend != null) return history.DisplayTrend;
            for (int i = history.Samples.Count - 1; i >= 0; i--)
            {
                var sample = history.Samples[i];
                double number;
                if (TryTrendValue(sample.kind, sample.value, out number))
                {
                    if (history.DisplayTrend == null) history.DisplayTrend = new DisplayTrendBuffer();
                    history.DisplayTrend.Append(number, 0);
                }
            }
            return history.DisplayTrend;
        }

        private void RecordDisplayTrend(ParameterHistory history, Reading reading)
        {
            if (!trackedTrendIds.Contains(reading.Id)) return;
            Reading previous;
            reading.TrendSourceRevision = Values.TryGetValue(reading.Id, out previous) && previous.SourceIP == reading.SourceIP
                ? previous.TrendSourceRevision : reading.DisplayRevision;
            double number;
            if (reading.Status != "有效" || !TryTrendValue(reading.EngineeringKind, reading.EngineeringValue, out number)) return;
            var series = EnsureDisplayTrend(history);
            if (series == null) history.DisplayTrend = series = new DisplayTrendBuffer();
            series.Append(number, reading.DisplayRevision);
        }

        private DisplayTrendUpdate ReadDisplayTrend(Reading reading, long after, bool reset)
        {
            var history = RuleHistoryById(reading.Id, reading.SourceIP);
            var series = history == null || reading.EngineeringKind == "text" ? null : EnsureDisplayTrend(history);
            bool replace = reset || reading.TrendSourceRevision > after;
            if (series != null) return series.Read(reading.Id, after, replace);
            return replace && !reset ? new DisplayTrendUpdate { id = reading.Id, replace = true, values = Array.Empty<double>() } : null;
        }

        private string DisplayTrendCursor(DisplaySelectionCache selection, string prior, out long after, out bool reset)
        {
            string prefix = trendInstance + ":" + generation + ":" + DecoderRevision + ":" + selection.TrendRevision + ":";
            after = 0;
            reset = prior == null || !prior.StartsWith(prefix, StringComparison.Ordinal) ||
                !Int64.TryParse(prior.Substring(prefix.Length), out after) || after < 0 || after > liveReadingRevision;
            return prefix + liveReadingRevision;
        }

        internal object ParameterViewportSnapshot(DisplaySelectionCache selection, ParameterViewportRequest request)
        {
            var chartIds = new HashSet<string>(request.trends ?? Array.Empty<string>());
            var seedIds = new HashSet<string>(request.seed ?? Array.Empty<string>());
            var rows = new List<LiveSnapshotRow>();
            var trends = new List<DisplayTrendUpdate>();
            var trendCleared = new List<string>();
            string trendCursor;
            bool trendReset;
            lock (Gate)
            {
                EnsureRuntimeIndexes();
                RefreshDisplayTrendSelection();
                long after;
                trendCursor = DisplayTrendCursor(selection, request.cursor, out after, out trendReset);
                double dataNow = HistorySeconds();
                DateTime now = DateTime.UtcNow;
                bool stopped = !Demo && !Listening;
                var seen = new HashSet<string>();
                foreach (string id in request.ids)
                {
                    if (!selection.SelectedIds.Contains(id) || !seen.Add(id)) continue;
                    Reading value;
                    Values.TryGetValue(id, out value);
                    rows.Add(LiveRow(id, value, LiveStatus(id, value, stopped, dataNow, now)));
                    if (!chartIds.Contains(id) || !selection.TrendIds.Contains(id)) continue;
                    long position=after;
                    bool seed=trendReset||seedIds.Contains(id);
                    if(request.cursors!=null)
                    {
                        string cursor;
                        request.cursors.TryGetValue(id,out cursor);
                        bool reset;
                        DisplayTrendCursor(selection,cursor,out position,out reset);
                        seed=reset;
                    }
                    if(seed||value==null)trendCleared.Add(id);
                    if(value==null||(!seed&&value.DisplayRevision<=position))continue;
                    var trend=ReadDisplayTrend(value,position,seed);
                    if (trend != null) trends.Add(trend);
                }
            }
            FormatSnapshotTimes(rows);
            return new { rows, trendUpdates = trends, trendCleared, trendCursor, trendReset };
        }
    }
}
