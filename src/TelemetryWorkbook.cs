using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace TelemetryMonitor
{
    internal sealed class TelemetryWorkbookExtras
    {
        public bool Disabled;
        public string Diagnostic, FullNote;
        public Dictionary<string,string> Enums;
        public List<EnumRange> EnumRanges;
    }

    public static partial class WorkbookReader
    {
        private const int TelemetryAnnotationColumns=142,ExcelColumnsRead=256, ExcelTextLimit=32767, ExtraChunkSize=24000;
        private const string TelemetryBiasColumn="解码偏置(DMS)",TelemetryExtraPrefix="DMS扩展定义";
        private static readonly string[] TelemetryHeaders={"软件变量;//(量纲)","是否为工程遥测","参数代号","参数名称",
            "起始字节","字节个数","结束字节","数据类型","起始位","终止位","位置","物理意义","处理公式",
            "公式系数","缺省显示类型","单位","精度","正常值范围","注释个数"};
        private static readonly double[] TelemetryWidths={22,15,18,30,12,12,12,18,10,10,24,34,16,16,17,10,8,18,12};
        private static readonly Dictionary<string,string> WorkbookTypeText=new Dictionary<string,string>(StringComparer.Ordinal)
        { {"uint","无符号整数"},{"int","有符号整数（补码）"},{"float32","单精度浮点"},{"float64","双精度浮点"},{"ascii","ASCII"},{"bcd","BCD"} };

        private sealed class ExportedTelemetrySheet
        {
            internal string Name,CodeHeader="参数代号";
            internal int HeaderRow=4;
            internal Parameter[] Parameters;
        }

        internal static byte[] ExportTelemetry(TelemetryCatalog catalog,string selectedSheet="")
        {
            var parameters=catalog.Parameters.ToLookup(p=>p.Group,StringComparer.Ordinal);
            var order=catalog.Sheets.Select(s=>s.Name).Concat(parameters.Select(g=>g.Key)).Distinct(StringComparer.Ordinal);
            var definitions=new List<ExportedTelemetrySheet>();
            var used=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var group in order.Where(name=>parameters.Contains(name)&&(selectedSheet.Length==0||name==selectedSheet)))
            {
                if(group.Length>31||group.IndexOfAny(new[]{':','\\','/','?','*','[',']'})>=0||group.Any(Char.IsControl)||group.StartsWith("'")||group.EndsWith("'")||!used.Add(group))
                    throw new ArgumentException("工作表名称无法按原名保存为Excel："+group+"。可改用JSON导出完整定义。");
                var info=catalog.Sheets.FirstOrDefault(s=>s.Name==group);
                int header=info!=null&&info.HeaderRow>0&&info.HeaderRow<=50?info.HeaderRow:4;
                definitions.Add(new ExportedTelemetrySheet{Name=group,HeaderRow=header,Parameters=parameters[group].ToArray(),
                    CodeHeader=info!=null&&info.CodeHeader=="占用参数代号"?info.CodeHeader:"参数代号"});
            }
            if(definitions.Count==0)throw new ArgumentException(selectedSheet.Length==0?"当前没有可导出的解码参数":"该解码表不存在或没有可导出的参数");
            if(definitions.Count>127)throw new ArgumentException("一次最多导出127张可重新导入的参数表，请按单表导出");
            string indexName="总表";
            for(int n=1;used.Contains(indexName);n++)indexName="导出目录"+n;
            definitions.Insert(0,new ExportedTelemetrySheet{Name=indexName});
            var bytes=WriteWorkbook(definitions,sheet=>sheet.Name,sheet=>sheet.Parameters==null?TelemetryWorkbookIndex(definitions):TelemetryWorksheet(sheet),TelemetryWorkbookStyles());
            using(var zip=new ZipArchive(new MemoryStream(bytes,false),ZipArchiveMode.Read))
            {
                if(bytes.Length>8*1024*1024||zip.Entries.Sum(e=>e.Length)>64L*1024*1024||zip.Entries.Any(e=>e.Length>24*1024*1024))
                    throw new ArgumentException("导出内容超过遥测Excel的导入容量，请按单表导出或使用JSON配置文件");
            }
            return bytes;
        }

        private static XElement TelemetryWorkbookIndex(List<ExportedTelemetrySheet> definitions)
        {
            var data=new XElement(S+"sheetData",
                new XElement(S+"row",new XAttribute("r",2),WorkbookCell(1,2,"遥测解码表",3)),
                new XElement(S+"row",new XAttribute("r",3),WorkbookCell(1,3,"参数表从第2张工作表开始读取。")),
                new XElement(S+"row",new XAttribute("r",5),WorkbookCell(1,5,"工作表",1),WorkbookCell(2,5,"参数数",1)));
            for(int i=1;i<definitions.Count;i++)
                data.Add(new XElement(S+"row",new XAttribute("r",5+i),WorkbookCell(1,5+i,definitions[i].Name),WorkbookCell(2,5+i,definitions[i].Parameters.Length)));
            return new XElement(S+"worksheet",new XElement(S+"cols",WorkbookWidth(1,1,39),WorkbookWidth(2,2,12)),data);
        }
        private static XElement TelemetryWorksheet(ExportedTelemetrySheet definition)
        {
            int headerNumber=definition.HeaderRow,rowNumber=headerNumber,maxExtra=0;
            var data=new XElement(S+"sheetData");
            if(headerNumber>2)data.Add(new XElement(S+"row",new XAttribute("r",2),WorkbookCell(4,2,definition.Name,3)));
            var header=new XElement(S+"row",new XAttribute("r",headerNumber),TelemetryHeaders.Select((text,index)=>
                WorkbookCell(index+1,headerNumber,index==2?definition.CodeHeader:text,1)));
            for(int i=1;i<=TelemetryAnnotationColumns;i++)header.Add(WorkbookCell(TelemetryHeaders.Length+i,headerNumber,"注释"+i,1));
            data.Add(header);
            bool hasBias=false;
            int remaining=definition.Parameters.Length;
            foreach(var parameter in definition.Parameters)
            {
                rowNumber=Math.Min(Math.Max(rowNumber+1,parameter.SourceRow),1048576-(--remaining));
                var extras=TelemetryExtrasFor(parameter);
                hasBias|=parameter.Bias!=0;
                maxExtra=Math.Max(maxExtra,WriteTelemetryRow(data,parameter,rowNumber,extras));
            }
            int biasColumn=TelemetryHeaders.Length+TelemetryAnnotationColumns+1;
            if(hasBias||maxExtra>0)header.Add(WorkbookCell(biasColumn,headerNumber,TelemetryBiasColumn,1));
            for(int index=1;index<=maxExtra;index++)header.Add(WorkbookCell(biasColumn+index,headerNumber,TelemetryExtraPrefix+index,1));
            var columns=new XElement(S+"cols",TelemetryWidths.Select((width,i)=>WorkbookWidth(i+1,i+1,width)),WorkbookWidth(20,biasColumn-1,18));
            if(hasBias||maxExtra>0)columns.Add(WorkbookWidth(biasColumn,biasColumn,18,!hasBias));
            if(maxExtra>0)columns.Add(WorkbookWidth(biasColumn+1,biasColumn+maxExtra,24,true));
            var views=new XElement(S+"sheetViews",new XElement(S+"sheetView",new XAttribute("workbookViewId",0),new XAttribute("showGridLines",0),
                new XElement(S+"pane",new XAttribute("xSplit",4),new XAttribute("ySplit",headerNumber),new XAttribute("topLeftCell","E"+(headerNumber+1)),
                    new XAttribute("activePane","bottomRight"),new XAttribute("state","frozen"))));
            return new XElement(S+"worksheet",views,columns,data);
        }

        private static int WriteTelemetryRow(XElement data,Parameter p,int number,TelemetryWorkbookExtras extra)
        {
            int endBit=p.BitStart<0?p.Length*8-1:p.BitStart+p.BitCount-1;
            var row=new XElement(S+"row",new XAttribute("r",number));data.Add(row);
            Action<int,object,int> write=(column,value,style)=>{if(value!=null&&!Equals(value,""))row.Add(WorkbookCell(column,number,value,style));};
            double start=p.Offset+(p.BitStart<0?0:p.BitStart/8.0),width=p.BitStart<0?p.Length:p.BitCount/8.0;
            string type;
            if(!WorkbookTypeText.TryGetValue(p.Type??"",out type))type="";
            write(3,p.Code,0);write(4,p.Name,0);write(5,start,0);write(6,width,0);write(7,start+width-1,0);write(8,type,0);
            if(p.BitStart>=0){write(9,"B"+p.BitStart,0);write(10,"B"+(endBit%8),0);}
            string position=p.Position;
            if(String.IsNullOrEmpty(position))position=p.BitStart<0?"Byte"+p.Offset+"~Byte"+(p.Offset+p.Length-1):
                "Byte"+p.Offset+"_B"+p.BitStart+"~Byte"+(p.Offset+endBit/8)+"_B"+(endBit%8);
            write(11,position,0);write(12,ExcelCellText(p.Note??""),2);
            write(14,p.Scale,0);write(15,p.Format,0);write(16,p.Unit,0);write(17,p.Precision,0);
            var annotations=p.Enums.Select(e=>e.Key+"："+e.Value)
                .Concat(p.EnumRanges.Select(r=>"["+r.Min.ToString("R",CultureInfo.InvariantCulture)+","+r.Max.ToString("R",CultureInfo.InvariantCulture)+"]："+r.Text));
            write(19,p.Enums.Count+p.EnumRanges.Count,0);
            int next=20,biasColumn=TelemetryHeaders.Length+TelemetryAnnotationColumns+1;
            foreach(string note in annotations.Take(TelemetryAnnotationColumns))write(next++,ExcelCellText(note),2);
            if(p.Bias!=0)write(biasColumn,p.Bias,0);
            if(extra==null)return 0;
            string encoded=JsonFile.Encode(extra);
            int part=0;
            for(int offset=0;offset<encoded.Length;)
            {
                int length=Math.Min(ExtraChunkSize,encoded.Length-offset);
                if(offset+length<encoded.Length&&Char.IsHighSurrogate(encoded[offset+length-1]))length--;
                int column=biasColumn+(++part);
                if(column>ExcelColumnsRead)throw new ArgumentException("参数“"+p.Code+"”的附加定义超过Excel可重新导入的容量，请使用JSON导出");
                write(column,encoded.Substring(offset,length),0);
                offset+=length;
            }
            return part;
        }
        private static string ExcelCellText(string value)
        {
            if(value.Length<=ExcelTextLimit)return value;
            return value.Substring(0,ExcelTextLimit-(Char.IsHighSurrogate(value[ExcelTextLimit-1])?1:0));
        }
        private static TelemetryWorkbookExtras TelemetryExtrasFor(Parameter p)
        {
            var parsed=new Parameter{Note=p.Note??""};
            bool different;
            try
            {
                if(parsed.Note.Length>0)ReadEnums(new TelemetryCatalog(),parsed);
                different=p.Enums.Count!=parsed.Enums.Count||p.Enums.Any(pair=>!parsed.Enums.ContainsKey(pair.Key)||parsed.Enums[pair.Key]!=pair.Value)||
                    p.EnumRanges.Count!=parsed.EnumRanges.Count||p.EnumRanges.Where((r,i)=>r.Min!=parsed.EnumRanges[i].Min||r.Max!=parsed.EnumRanges[i].Max||r.Text!=parsed.EnumRanges[i].Text).Any();
            }
            catch(ArgumentException){different=true;}
            catch(OverflowException){different=true;}
            string fullNote=parsed.Note.Length>ExcelTextLimit||parsed.Note!=parsed.Note.Trim()?parsed.Note:null;
            if(!different&&p.Supported&&fullNote==null)return null;
            return new TelemetryWorkbookExtras{Disabled=!p.Supported,Diagnostic=p.Supported?null:p.Diagnostic,FullNote=fullNote,
                Enums=different?p.Enums:null,EnumRanges=different?p.EnumRanges:null};
        }
        private static bool IsTelemetryExtra(string name)
        {return name==TelemetryBiasColumn||name.StartsWith(TelemetryExtraPrefix,StringComparison.Ordinal);}
        private static TelemetryWorkbookExtras ReadTelemetryExtras(Dictionary<string,string> values)
        {
            var data=new StringBuilder();string part;
            for(int index=1;values.TryGetValue(TelemetryExtraPrefix+index,out part)&&!String.IsNullOrEmpty(part);index++)data.Append(part);
            if(data.Length==0)return null;
            TelemetryWorkbookExtras extra;
            try{extra=JsonFile.Decode<TelemetryWorkbookExtras>(data.ToString());}
            catch(ArgumentException){throw new ArgumentException("DMS附加解码定义内容有误");}
            catch(InvalidOperationException){throw new ArgumentException("DMS附加解码定义内容有误");}
            if(extra==null||(extra.Diagnostic??"").Length>4000||(extra.FullNote??"").Length>100000||
                (extra.Enums!=null&&extra.Enums.Count>4096)||(extra.EnumRanges!=null&&(extra.EnumRanges.Count>4096||extra.EnumRanges.Any(r=>
                r==null||Double.IsNaN(r.Min)||Double.IsInfinity(r.Min)||Double.IsNaN(r.Max)||Double.IsInfinity(r.Max)||r.Min>r.Max))))
                throw new ArgumentException("DMS附加解码定义内容无效或过长");
            return extra;
        }
        private static XElement TelemetryWorkbookStyles()
        {
            Func<string,double,bool,XElement> font=(name,size,bold)=>new XElement(S+"font",bold?new XElement(S+"b"):null,
                new XElement(S+"sz",new XAttribute("val",size)),new XElement(S+"name",new XAttribute("val",name)));
            Func<int,int,bool,bool,XElement> xf=(fontId,fillId,center,wrap)=>new XElement(S+"xf",new XAttribute("numFmtId",0),new XAttribute("fontId",fontId),
                new XAttribute("fillId",fillId),new XAttribute("borderId",0),new XAttribute("xfId",0),new XAttribute("applyAlignment",1),new XAttribute("applyFont",1),new XAttribute("applyFill",1),
                new XElement(S+"alignment",new XAttribute("vertical","center"),center?new XAttribute("horizontal","center"):null,wrap?new XAttribute("wrapText",1):null));
            return new XElement(S+"styleSheet",
                new XElement(S+"fonts",new XAttribute("count",3),font("Microsoft YaHei",10,false),font("Microsoft YaHei",10,true),font("Microsoft YaHei",14,true)),
                new XElement(S+"fills",new XAttribute("count",3),new XElement(S+"fill",new XElement(S+"patternFill",new XAttribute("patternType","none"))),
                    new XElement(S+"fill",new XElement(S+"patternFill",new XAttribute("patternType","gray125"))),
                    new XElement(S+"fill",new XElement(S+"patternFill",new XAttribute("patternType","solid"),new XElement(S+"fgColor",new XAttribute("rgb","FFF2F2F2")),new XElement(S+"bgColor",new XAttribute("indexed",64))))),
                new XElement(S+"borders",new XAttribute("count",1),new XElement(S+"border",new XElement(S+"left"),new XElement(S+"right"),new XElement(S+"top"),new XElement(S+"bottom"),new XElement(S+"diagonal"))),
                new XElement(S+"cellStyleXfs",new XAttribute("count",1),new XElement(S+"xf",new XAttribute("numFmtId",0),new XAttribute("fontId",0),new XAttribute("fillId",0),new XAttribute("borderId",0))),
                new XElement(S+"cellXfs",new XAttribute("count",4),xf(0,0,false,false),xf(1,2,true,false),xf(0,0,false,true),xf(2,0,false,false)),
                new XElement(S+"cellStyles",new XAttribute("count",1),new XElement(S+"cellStyle",new XAttribute("name","Normal"),new XAttribute("xfId",0),new XAttribute("builtinId",0))));
        }
    }
}
