using System;
using System.Collections.Generic;
using System.Text;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace TelemetryMonitor
{
    // Scan the UTF-8 frame without creating objects for unselected fields.
    internal sealed class CompactCurveFrame
    {
        private const int MaxLength = 64 * 1024 * 1024;
        private byte[] json, decompressed;
        private int offset, length, position, index;
        private bool finished;

        internal void Open(byte[] packed)
        {
            if (packed.Length == 0) throw new InvalidDataException("历史数据内容为空");
            if (packed[0] == 0) { json = packed; offset = 1; length = packed.Length; }
            else
            {
                if (packed[0] != 1) throw new InvalidDataException("历史数据压缩标识无效");
                if (decompressed == null) decompressed = new byte[8192];
                length = offset = 0;
                using (var input = new MemoryStream(packed, 1, packed.Length - 1))
                using (var stream = new DeflateStream(input, CompressionMode.Decompress))
                {
                    for (;;)
                    {
                        if (length == decompressed.Length)
                        {
                            int next = stream.ReadByte();
                            if (next < 0) break;
                            if (length == MaxLength) throw new InvalidDataException("历史记录解压后过大");
                            Array.Resize(ref decompressed, Math.Min(MaxLength, length * 2));
                            decompressed[length++] = (byte)next;
                        }
                        int n = stream.Read(decompressed, length, decompressed.Length - length);
                        if (n == 0) break;
                        length += n;
                    }
                }
                json = decompressed;
            }
            Rewind();
        }

        internal void Rewind()
        {
            position = offset; index = 0; finished = false;
            if (Next() != '[') throw new FormatException("历史参数帧格式无效");
        }

        internal bool Read(int target, bool valueOnly, out string value, out string kind, out string quality)
        {
            value = kind = quality = null;
            while (!finished && index <= target)
            {
                Space();
                if (position == length || json[position] == ']') { finished = true; break; }
                int start = position;
                int token = Next();
                if (token == '[')
                {
                    while (position < length && json[position] != ']')
                        if (json[position++] == '"') SkipString();
                    if (position == length) throw new FormatException("历史参数单元格不完整");
                    position++;
                }
                else if (token == 'n' && position + 2 < length && json[position] == 'u' &&
                    json[position + 1] == 'l' && json[position + 2] == 'l') position += 3;
                else throw new FormatException("历史参数单元格格式无效");
                int end = position;
                int separator = Next();
                if (separator == ']') finished = true;
                else if (separator != ',') throw new FormatException("历史参数帧分隔符无效");
                if (index++ != target) continue;
                if (token != '[') return false;
                int cursor = start + 1;
                if (TryPlainString(ref cursor, end, out value) && (valueOnly ||
                    (Comma(ref cursor,end) && TryPlainString(ref cursor,end,out kind) &&
                     Comma(ref cursor,end) && TryPlainString(ref cursor,end,out quality)))) return true;
                var fields = HistoryJson.Decode<string[]>(Encoding.UTF8.GetString(json, start, end-start));
                value = fields[0]; kind = fields[1]; quality = fields[2];
                return true;
            }
            return false;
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
            while (position < length)
            {
                byte item = json[position++];
                if (item == '"') return;
                if (item == '\\') position++;
            }
            throw new FormatException("历史参数字符串不完整");
        }

        private void Space()
        {
            while (position < length)
            {
                byte item = json[position];
                if (!Whitespace(item)) break;
                position++;
            }
        }

        private int Next()
        {
            Space();
            return position < length ? json[position++] : -1;
        }
    }

    internal sealed partial class CompactHistoryStore
    {
        private sealed class CurveValues
        {
            internal long Ticks;
            internal CurveLayout Layout;
            internal HistoryCurveSample[] Values;

            internal void AddTo(HistoryCurve[] curves)
            {
                var horizontal=Layout.HorizontalSlot<0 ? null : Values[Layout.HorizontalSlot];
                if (horizontal!=null)
                    foreach (int axis in Layout.MissingY) curves[axis].Add(Ticks,horizontal,null);
                for (int slot=0;slot<Values.Length;slot++)
                {
                    int axis=Layout.Axes[slot];
                    if (axis<curves.Length && (horizontal!=null || Values[slot]!=null))
                        curves[axis].Add(Ticks,horizontal,Values[slot]);
                }
            }
        }

        private sealed class CurveColumn
        {
            internal int Index, Slot;
        }

        private sealed class CurveLayout
        {
            internal CurveColumn[] Columns;
            internal int[] Axes, MissingY;
            internal int HorizontalSlot;
        }

        private static Dictionary<long, CurveLayout> CurveLayouts(Dictionary<long, StoredLayout> layouts,
            HistoryQuery query, Dictionary<string, int> axes, int xAxis, int yCount)
        {
            var result = new Dictionary<long, CurveLayout>();
            var packet = query.Selection("packet");
            foreach (var entry in layouts)
            {
                var layout = entry.Value;
                if (!Includes(packet, layout.PacketId, layout.PacketName, true)) continue;
                var columns = new List<CurveColumn>();
                var slots = new Dictionary<int,int>();
                for (int i = 0; i < layout.Fields.Length; i++)
                {
                    int axis;
                    var field = layout.Fields[i];
                    if (axes.TryGetValue(field[0], out axis) && ParameterMatches(query, field))
                    {
                        int slot;
                        if (!slots.TryGetValue(axis,out slot)) { slot=slots.Count; slots.Add(axis,slot); }
                        columns.Add(new CurveColumn { Index=i, Slot=slot });
                    }
                }
                if (columns.Count != 0)
                {
                    int xSlot;
                    bool hasX=slots.TryGetValue(xAxis,out xSlot);
                    result.Add(entry.Key,new CurveLayout { Columns=columns.ToArray(),
                        Axes=slots.OrderBy(item=>item.Value).Select(item=>item.Key).ToArray(),
                        HorizontalSlot=hasX?xSlot:-1,
                        MissingY=hasX?Enumerable.Range(0,yCount).Where(axis=>!slots.ContainsKey(axis)).ToArray():new int[0] });
                }
            }
            return result;
        }

        internal void VisitCurveFrames(string root, HistoryStorageConfiguration settings, HistoryQuery query,
            Dictionary<string, int> axes, int xAxis, HistoryCurve[] curves, Action check)
        {
            if (!settings.CanQuery) return;
            using (var database = OpenReader(root, settings, HistoryPostgresClient.Deadline(35)))
            {
                if (!database.HasTables()) return;
                database.BeginSnapshot();
                var layouts = ReadLayouts(database);
                var mapping = CurveLayouts(layouts, query, axes, xAxis, curves.Length);
                if (mapping.Count == 0) return;
                var quality = query.Selection("quality");
                var batches = ParameterBatches(database, query, new CompactHistoryCursor(), mapping.Keys, layouts.Count, null, 512);
                foreach (var batch in ProjectBatches(batches, (reader, frame) =>
                {
                    var layout = mapping[frame.Layout];
                    var columns = layout.Columns;
                    var values = new HistoryCurveSample[layout.Axes.Length];
                    reader.Open(frame.Data);
                    for (int i=0; i<columns.Length; i++)
                    {
                        string value, kind, state;
                        if (reader.Read(columns[i].Index, false, out value, out kind, out state) && Includes(quality,state))
                            values[columns[i].Slot] = HistoryCurveSample.Create(frame.Ticks,value,kind,state);
                    }
                    return new CurveValues { Layout=layout, Values=values, Ticks=frame.Ticks };
                }))
                    foreach (var frame in batch) { check(); frame.AddTo(curves); }
            }
        }
    }
}
