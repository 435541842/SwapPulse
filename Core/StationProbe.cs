using MQTTnet;
using MQTTnet.Client;
using System.Text.Json;
using System.Threading.Channels;

// 一次性站端联调工具。测试和外部协议适配器可以按行喂入 JSON，回执由真实消费者生成。
public static class StationProbe
{
    public static async Task Run(int station)
    {
        using var mqtt=Wire.Factory.CreateMqttClient();
        var receipts=Channel.CreateUnbounded<Guid>();
        mqtt.ApplicationMessageReceivedAsync+=a=>{
            if(a.ApplicationMessage.PayloadSegment.Count>=16)
                receipts.Writer.TryWrite(new Guid(a.ApplicationMessage.PayloadSegment.AsSpan()[..16]));
            return Task.CompletedTask;
        };
        await Wire.Dial(mqtt,Certificates.Secure("probe-"+Guid.NewGuid().ToString("N"),"edge1",1883,station.ToString()),default);
        await Wire.Subscribe(mqtt,$"swap/{station}/ack",default);
        while(await Console.In.ReadLineAsync() is string line)
        {
            var row=JsonSerializer.Deserialize<Swap>(line,JsonSerializerOptions.Web)!;
            if(row.StationId!=station || row.ViaSite!=0 || row.Run!=null || !Orders.Valid(row))throw new InvalidDataException();
            var reply=await mqtt.PublishAsync(Wire.Message(Wire.Topic(station),JsonSerializer.SerializeToUtf8Bytes(row)));
            if(!reply.IsSuccess)throw new IOException("MQTT 发送失败");
            bool ack=false;
            using var timeout=new CancellationTokenSource(4000);
            try{while(await receipts.Reader.ReadAsync(timeout.Token)!=row.Id){}ack=true;}
            catch(OperationCanceledException){}
            Console.WriteLine(JsonSerializer.Serialize(new{id=row.Id,ack}));
        }
    }
}
