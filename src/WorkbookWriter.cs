using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Xml.Linq;

namespace TelemetryMonitor
{
    public static partial class WorkbookReader
    {
        private static readonly XNamespace PackageRelationships="http://schemas.openxmlformats.org/package/2006/relationships";
        private static readonly XNamespace ContentTypes="http://schemas.openxmlformats.org/package/2006/content-types";
        private const string WorkbookContent="application/vnd.openxmlformats-officedocument.spreadsheetml.";

        private static byte[] WriteWorkbook<T>(IList<T> definitions,Func<T,string> name,Func<T,XElement> worksheet,XElement styles=null)
        {
            var sheets=new XElement(S+"sheets");
            var book=new XElement(S+"workbook",new XAttribute(XNamespace.Xmlns+"r",R),sheets);
            var links=new XElement(PackageRelationships+"Relationships");
            var types=new XElement(ContentTypes+"Types",
                new XElement(ContentTypes+"Default",new XAttribute("Extension","rels"),new XAttribute("ContentType","application/vnd.openxmlformats-package.relationships+xml")),
                new XElement(ContentTypes+"Default",new XAttribute("Extension","xml"),new XAttribute("ContentType","application/xml")),
                WorkbookPart("workbook.xml",WorkbookContent+"sheet.main+xml"));
            using(var memory=new MemoryStream())
            {
                using(var zip=new ZipArchive(memory,ZipArchiveMode.Create,true))
                {
                    for(int i=0;i<definitions.Count;i++)
                    {
                        int index=i+1;
                        string target="worksheets/sheet"+index+".xml",id="rId"+index;
                        sheets.Add(new XElement(S+"sheet",new XAttribute("name",name(definitions[i])),new XAttribute("sheetId",index),new XAttribute(R+"id",id)));
                        links.Add(WorkbookLink(id,"worksheet",target));
                        types.Add(WorkbookPart(target,WorkbookContent+"worksheet+xml"));
                        WriteWorkbookPart(zip,"xl/"+target,worksheet(definitions[i]));
                    }
                    if(styles!=null)
                    {
                        book.AddFirst(new XElement(S+"bookViews",new XElement(S+"workbookView",new XAttribute("activeTab",0))));
                        book.Add(new XElement(S+"calcPr",new XAttribute("calcMode","autoNoTable"),new XAttribute("iterate",1),
                            new XAttribute("iterateCount",100),new XAttribute("iterateDelta",0.001)));
                        links.Add(WorkbookLink("rIdStyles","styles","styles.xml"));
                        types.Add(WorkbookPart("styles.xml",WorkbookContent+"styles+xml"));
                        WriteWorkbookPart(zip,"xl/styles.xml",styles);
                    }
                    WriteWorkbookPart(zip,"xl/workbook.xml",book);
                    WriteWorkbookPart(zip,"xl/_rels/workbook.xml.rels",links);
                    WriteWorkbookPart(zip,"[Content_Types].xml",types);
                    WriteWorkbookPart(zip,"_rels/.rels",new XElement(PackageRelationships+"Relationships",WorkbookLink("rId1","officeDocument","xl/workbook.xml")));
                }
                return memory.ToArray();
            }
        }
        private static XElement WorkbookLink(string id,string type,string target)
        {return new XElement(PackageRelationships+"Relationship",new XAttribute("Id",id),new XAttribute("Type",R.NamespaceName+"/"+type),new XAttribute("Target",target));}
        private static XElement WorkbookPart(string path,string type)
        {return new XElement(ContentTypes+"Override",new XAttribute("PartName","/xl/"+path),new XAttribute("ContentType",type));}
        private static void WriteWorkbookPart(ZipArchive zip,string path,XElement xml)
        {using(var stream=zip.CreateEntry(path).Open())new XDocument(new XDeclaration("1.0","utf-8","yes"),xml).Save(stream,SaveOptions.DisableFormatting);}

        private static string WorkbookColumn(int column)
        {
            string address="";
            for(int index=column;index>0;index=(index-1)/26)address=(char)('A'+(index-1)%26)+address;
            return address;
        }
        private static XElement WorkbookCell(int column,int row,object value,int style=0)
        {
            var cell=new XElement(S+"c",new XAttribute("r",WorkbookColumn(column)+row));
            if(style!=0)cell.Add(new XAttribute("s",style));
            if(value is string)
                cell.Add(new XAttribute("t","inlineStr"),new XElement(S+"is",new XElement(S+"t",new XAttribute(XNamespace.Xml+"space","preserve"),(string)value)));
            else cell.Add(new XAttribute("t","n"),new XElement(S+"v",value));
            return cell;
        }
        private static XElement WorkbookWidth(int min,int max,double width,bool hidden=false)
        {
            var column=new XElement(S+"col",new XAttribute("min",min),new XAttribute("max",max),new XAttribute("width",width),new XAttribute("customWidth",1));
            if(hidden)column.Add(new XAttribute("hidden",1));
            return column;
        }
    }
}
