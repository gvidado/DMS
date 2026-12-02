using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TelemetryMonitor
{
    public sealed partial class Monitor
    {
        internal HistoryStorage History;

        internal void AttachHistory(HistoryStorage storage)
        {
            lock(Gate)
            {
                History=storage;
                if(storage!=null)Outgoing.Captured+=HistoryCapturedCommand;
            }
        }

        private HistoryRecord BeginHistoryPacket(byte[] data,string ip,bool simulated,int port,EventStamp stamp,string destination)
        {
            if(History==null||!History.RecordingEnabled||simulated)return null;
            var record=History.Record("PACKET",stamp);
            record.SourceIP=ip;
            record.SourcePort=port;
            record.DestinationIP=destination??"";
            record.DestinationPort=Config.UdpPort;
            record.Status="UNRECOGNIZED";
            if(data.Length>=2)record.OuterSourceId=Protocol.U16(data,0);
            return record;
        }
        private void FillHistoryPacket(HistoryRecord record,Packet packet,byte[] data)
        {
            if(record==null||packet==null)return;
            record.PacketId=packet.PacketId??"";
            record.PacketName=packet.PacketName??"";
            record.Apid=packet.Apid;
            ArchiveHistorySpp(record,data,packet.Offset);
        }
        private static void ArchiveHistorySpp(HistoryRecord record,byte[] data,int offset)
        {
            if(offset<0||offset>data.Length-6)return;
            int length=Protocol.U16(data,offset+4)+7;
            if(length>data.Length-offset)return;
            record.PayloadBytes=new byte[length];
            Buffer.BlockCopy(data,offset,record.PayloadBytes,0,length);
            record.EstimatedBytes+=length;
        }
        private static HistoryValue HistorySample(Reading reading)
        {return new HistoryValue{Value=reading.EngineeringText,ValueKind=reading.EngineeringKind,Quality=reading.Status};}
        private void FinishHistoryPacket(HistoryRecord record,HistoryValue[] samples,int count)
        {
            if(record==null||(!CompactHistoryStore.CompletePacket(record)&&count==0))return;
            if(count>0)
            {
                if(samples.Length!=count)Array.Resize(ref samples,count);
                record.Samples=samples;
                record.EstimatedBytes+=count*120;
            }
            History.Enqueue(record);
        }

        private void HistoryCapturedCommand(SendRecord capture)
        {
            var storage=History;
            if(storage==null||!storage.RecordingEnabled)return;
            var record=storage.Record("COMMAND_CAPTURE",EventStamp.At(capture.ObservedMonotonic));
            record.SourceIP=capture.SourceIP;record.SourcePort=capture.SourcePort;
            record.DestinationIP=capture.DestinationIP;record.DestinationPort=capture.DestinationPort;
            record.StoredPayloadLength=capture.Payload.Length;
            var codes=new HashSet<string>(StringComparer.Ordinal);var names=new HashSet<string>(StringComparer.Ordinal);
            foreach(var command in Outgoing.Commands.MatchingEntries(capture.Payload))
            {
                foreach(var category in command.Categories.Where(c=>ObservedCommands.CategoryMatches(command,c,capture.DestinationIP)))codes.Add(category.Code);
                foreach(var binding in tcBindings.Bindings.Where(b=>command.MatchesNumber(b.Number)))codes.Add(binding.Code);
                if(!String.IsNullOrEmpty(command.Name))names.Add(command.Name);
            }
            record.CompactCommandCodes=codes.OrderBy(c=>c,StringComparer.Ordinal).ToArray();
            record.CompactCommandNames=names.OrderBy(n=>n,StringComparer.Ordinal).ToArray();
            try { storage.Enqueue(record); }
            catch(IOException error) { Note("error",error.Message); }
            catch(InvalidOperationException error) { Note("error",error.Message); }
        }
    }
}
