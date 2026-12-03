using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace TelemetryMonitor
{
    // A compact frame is an array of [value, kind, quality] cells. Find the
    // selected cells in the UTF-8 payload and deserialize only those cells.
    internal sealed class CompactCurveFrame
    {
        private readonly byte[] json;
        private int position, index;
        private bool finished;

        internal CompactCurveFrame(byte[] json, int offset)
        {
            this.json = json;
            position = offset;
            if (Next() != '[') throw new FormatException("历史参数帧格式无效");
        }

        internal string[] Read(int target)
        {
            while (!finished && index <= target)
            {
                Space();
                if (position == json.Length || json[position] == ']') { finished = true; break; }
                int start = position;
                int token = Next();
                if (token == '[')
                {
                    while (position < json.Length && json[position] != ']')
                    {
                        if (json[position++] == '"') SkipString();
                    }
                    if (position == json.Length) throw new FormatException("历史参数单元格不完整");
                    position++;
                }
                else if (token == 'n' && position + 2 < json.Length && json[position] == 'u' &&
                    json[position + 1] == 'l' && json[position + 2] == 'l') position += 3;
                else throw new FormatException("历史参数单元格格式无效");
                int length = position - start;
                int separator = Next();
                if (separator == ']') finished = true;
                else if (separator != ',') throw new FormatException("历史参数帧分隔符无效");
                if (index++ == target) return token == '[' ? HistoryJson.Decode<string[]>(Encoding.UTF8.GetString(json, start, length)) : null;
            }
            return null;
        }

        private void SkipString()
        {
            while (position < json.Length)
            {
                byte item = json[position++];
                if (item == '"') return;
                if (item == '\\') position++;
            }
            throw new FormatException("历史参数字符串不完整");
        }

        private void Space()
        {
            while (position < json.Length)
            {
                byte item = json[position];
                if (item != ' ' && item != '\t' && item != '\r' && item != '\n') break;
                position++;
            }
        }

        private int Next()
        {
            Space();
            return position < json.Length ? json[position++] : -1;
        }
    }

    internal sealed partial class CompactHistoryStore
    {
        private sealed class CurveColumn
        {
            internal int Index, Axis;
        }

        private sealed class CurveLayout
        {
            internal CurveColumn[] Columns;
            internal bool ReadWholeFrame;
        }

        private static Dictionary<long, CurveLayout> CurveLayouts(Dictionary<long, StoredLayout> layouts,
            HistoryQuery query, Dictionary<string, int> axes)
        {
            var result = new Dictionary<long, CurveLayout>();
            var packet = query.Selection("packet");
            foreach (var entry in layouts)
            {
                var layout = entry.Value;
                if (!Includes(packet, layout.PacketId, layout.PacketName, true)) continue;
                var columns = new List<CurveColumn>();
                for (int i = 0; i < layout.Fields.Length; i++)
                {
                    int axis;
                    var field = layout.Fields[i];
                    if (axes.TryGetValue(field[0], out axis) && ParameterMatches(query, field))
                        columns.Add(new CurveColumn { Index = i, Axis = axis });
                }
                if (columns.Count != 0)
                    result.Add(entry.Key, new CurveLayout { Columns = columns.ToArray(),
                        ReadWholeFrame = columns.Count >= 8 && columns.Count * 4 >= layout.Fields.Length });
            }
            return result;
        }

        private static void ProjectCurveFrame(byte[] packed, CurveLayout layout, HistorySelection quality, long ticks,
            Dictionary<int, HistoryCurveSample> samples)
        {
            int offset = packed.Length > 0 && packed[0] == 0 ? 1 : 0;
            byte[] json = offset == 0 ? Unpack(packed) : packed;
            var reader = layout.ReadWholeFrame ? null : new CompactCurveFrame(json, offset);
            var cells = reader == null ? HistoryJson.Decode<string[][]>(Encoding.UTF8.GetString(json, offset, json.Length - offset)) : null;
            foreach (var column in layout.Columns)
            {
                var cell = reader != null ? reader.Read(column.Index) : column.Index < cells.Length ? cells[column.Index] : null;
                if (cell == null || !Includes(quality, cell[2])) continue;
                samples[column.Axis] = HistoryCurveSample.Create(ticks, cell[0], cell[1], cell[2]);
            }
        }

        internal void VisitCurveFrames(string root, HistoryStorageConfiguration settings, HistoryQuery query,
            Dictionary<string, int> axes, Action check, Action<long, Dictionary<int, HistoryCurveSample>> visit)
        {
            if (!settings.CanQuery) return;
            using (var database = OpenReader(root, settings, HistoryPostgresClient.Deadline(35)))
            {
                if (!database.HasTables()) return;
                database.BeginSnapshot();
                var layouts = ReadLayouts(database);
                var mapping = CurveLayouts(layouts, query, axes);
                if (mapping.Count == 0) return;
                string sql = "SELECT id,ticks,layout,pg_catalog.encode(data,'base64') AS data FROM " + Schema +
                    "parameters WHERE ticks BETWEEN $1 AND $2 AND (ticks,id) > ($3,$4)";
                string lower = SqlNumber(TimeBound(query.Start));
                var arguments = new List<string> { lower, SqlNumber(TimeBound(query.End)), lower, "0" };
                if (mapping.Count < layouts.Count)
                {
                    arguments.Add("{" + String.Join(",", mapping.Keys.Select(SqlNumber)) + "}");
                    sql += " AND layout=ANY($5::bigint[])";
                }
                const int batchSize = 256;
                sql += " ORDER BY ticks,id LIMIT " + SqlNumber(batchSize);
                var args = arguments.ToArray();
                var quality = query.Selection("quality");
                var samples = new Dictionary<int, HistoryCurveSample>();
                while (true)
                {
                    check();
                    var records = database.Query(sql, args);
                    foreach (var row in records)
                    {
                        check();
                        args[2] = row["ticks"];
                        args[3] = row["id"];
                        long ticks = Number(row, "ticks");
                        samples.Clear();
                        ProjectCurveFrame(Convert.FromBase64String(row["data"]), mapping[Number(row, "layout")], quality, ticks, samples);
                        visit(ticks, samples);
                    }
                    if (records.Count < batchSize) return;
                }
            }
        }
    }
}
