using System;
using System.Collections.Generic;
using System.Text;

namespace TelemetryMonitor
{
    // Scan the UTF-8 frame without creating objects for unselected fields.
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

        internal string[] Read(int target, bool valueOnly = false)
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
                if (index++ == target) return token == '[' ? DecodeCell(start, length, valueOnly) : null;
            }
            return null;
        }

        private string[] DecodeCell(int start, int length, bool valueOnly)
        {
            int cursor=start+1,end=start+length;
            string value,kind,quality;
            if(TryPlainString(ref cursor,end,out value))
            {
                if(valueOnly)return new[]{value,null,null};
                if(Comma(ref cursor,end)&&TryPlainString(ref cursor,end,out kind)&&
                    Comma(ref cursor,end)&&TryPlainString(ref cursor,end,out quality))
                    return new[]{value,kind,quality};
            }
            return HistoryJson.Decode<string[]>(Encoding.UTF8.GetString(json,start,length));
        }

        private bool TryPlainString(ref int cursor,int end,out string value)
        {
            value=null;
            while(cursor<end&&Whitespace(json[cursor]))cursor++;
            if(cursor>=end||json[cursor++]!='"')return false;
            int start=cursor;
            while(cursor<end)
            {
                byte item=json[cursor++];
                if(item=='\\')return false;
                if(item=='"')
                {
                    value=Encoding.UTF8.GetString(json,start,cursor-start-1);
                    return true;
                }
            }
            return false;
        }

        private bool Comma(ref int cursor,int end)
        {
            while(cursor<end&&Whitespace(json[cursor]))cursor++;
            return cursor<end&&json[cursor++]==',';
        }

        private static bool Whitespace(byte item)
        { return item==' '||item=='\t'||item=='\r'||item=='\n'; }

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
                if (!Whitespace(item)) break;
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
            var reader = layout.ReadWholeFrame ? null : OpenCompactFrame(packed);
            var cells = reader == null ? Decode<string[][]>(packed) : null;
            foreach (var column in layout.Columns)
            {
                var cell = reader != null ? reader.Read(column.Index) : column.Index < cells.Length ? cells[column.Index] : null;
                if (cell == null || !Includes(quality, cell[2])) continue;
                samples[column.Axis] = HistoryCurveSample.Create(ticks, cell[0], cell[1], cell[2]);
            }
        }

        private static CompactCurveFrame OpenCompactFrame(byte[] packed)
        {
            return packed.Length > 0 && packed[0] == 0 ? new CompactCurveFrame(packed, 1) :
                new CompactCurveFrame(Unpack(packed), 0);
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
                var quality = query.Selection("quality");
                var samples = new Dictionary<int, HistoryCurveSample>();
                foreach (var frame in ParameterFrames(database, query, new CompactHistoryCursor(),
                    mapping.Keys, layouts.Count, null, 512))
                {
                    check();
                    samples.Clear();
                    ProjectCurveFrame(frame.Data, mapping[frame.Layout], quality, frame.Ticks, samples);
                    visit(frame.Ticks, samples);
                }
            }
        }
    }
}
