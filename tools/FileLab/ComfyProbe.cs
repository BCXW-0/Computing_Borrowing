using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

// Fixed local workflow. No graph, node names, file paths or URLs come from the sender.
internal static class ComfyProbe {
    const string Base="http://127.0.0.1:8188";
    const int MaxBytes=4194304;
    static IDictionary<string,object> Map(object value){return (IDictionary<string,object>)value;}
    static object[] Items(object value){return ((IEnumerable)value).Cast<object>().ToArray();}
    static IDictionary<string,object> Json(byte[] bytes){
        return Map(new JavaScriptSerializer{MaxJsonLength=MaxBytes}.DeserializeObject(Encoding.UTF8.GetString(bytes)));
    }
    static IDictionary<string,object> Call(string route,object body=null){
        var request=(HttpWebRequest)WebRequest.Create(Base+route);
        request.Proxy=null;request.AllowAutoRedirect=false;request.KeepAlive=false;
        request.Timeout=request.ReadWriteTimeout=3500;
        if(body!=null){
            request.Method="POST";request.ContentType="application/json";
            byte[] payload=Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(body));
            request.ContentLength=payload.Length;
            using(var dst=request.GetRequestStream())dst.Write(payload,0,payload.Length);
        }
        using(var response=(HttpWebResponse)request.GetResponse())
        using(var stream=response.GetResponseStream())
        using(var bytes=new MemoryStream()){
            Compute.Require(response.StatusCode==HttpStatusCode.OK&&response.ContentLength<=MaxBytes);
            var block=new byte[8192];int n;
            while((n=stream.Read(block,0,block.Length))>0){
                Compute.Require(bytes.Length+n<=MaxBytes);bytes.Write(block,0,n);
            }
            return Json(bytes.ToArray());
        }
    }
    static bool QueueEmpty(){
        var status=Map(Call("/prompt")["exec_info"]);
        return Convert.ToInt32(status["queue_remaining"])==0;
    }
    static string Model(){
        var node=Map(Call("/object_info/CheckpointLoaderSimple")["CheckpointLoaderSimple"]);
        var required=Map(Map(node["input"])["required"]);
        return Items(Items(required["ckpt_name"])[0]).OfType<string>().FirstOrDefault(s=>{
            var name=s.ToLowerInvariant();
            return !name.Contains("..")&&!name.Contains(":")&&!name.Contains("/")&&!name.Contains("\\")&&
                name.EndsWith(".safetensors")&&!name.Contains("inpaint")&&!name.Contains("refiner")&&
                (name.Contains("v1-5-pruned")||name.Contains("sd15")||name.Contains("sd_xl_base")||
                name.Contains("illustrious")||name.Contains("animagine")||name.Contains("dreamshaper_8"));
        });
    }
    static bool SocketOutput(){return Call("/object_info/SaveImageWebsocket").ContainsKey("SaveImageWebsocket");}
    static bool CompatibleDevice(){
        var devices=Items(Call("/system_stats")["devices"]);
        return devices.Length==1&&Convert.ToString(Map(devices[0])["type"])=="cuda"&&
            Convert.ToInt32(Map(devices[0])["index"])==0;
    }
    internal static string Check(CancellationToken token){
        return Diagnose(token,QueueEmpty,CompatibleDevice,()=>Model()!=null,SocketOutput);
    }
    // Only fixed GET probes. Do not display response bodies, model names or system paths.
    internal static string Diagnose(CancellationToken token,Func<bool> empty,Func<bool> device,
        Func<bool> model,Func<bool> output){
        string stage="任务队列";
        const string prefix="ComfyUI 8188 · ";
        try{
            token.ThrowIfCancellationRequested();
            if(!empty())return prefix+"队列忙，已停止检查。";
            token.ThrowIfCancellationRequested();
            stage="计算设备";
            if(!device())return prefix+"设备不符合单卡 CUDA 0 要求。";
            token.ThrowIfCancellationRequested();
            stage="模型列表";
            if(!model())return prefix+"未匹配到允许使用的检查点。";
            token.ThrowIfCancellationRequested();
            stage="直接收图节点";
            if(!output())return prefix+"缺少 SaveImageWebsocket 节点。";
            return prefix+"队列空，设备、模型和直接收图节点检查通过。未提交任务。";
        }catch(WebException ex){
            if(ex.Response!=null)ex.Response.Close();
            string cause=ex.Status==WebExceptionStatus.ConnectFailure?"连接失败":
                ex.Status==WebExceptionStatus.Timeout?"超时":ex.Status==WebExceptionStatus.ProtocolError?
                "返回 HTTP 错误":"通信失败";
            return prefix+stage+cause+"，未提交任务。";
        }catch(OperationCanceledException){throw;}
        catch{return prefix+stage+"响应不兼容，未提交任务。";}
    }
    static object Node(string type,object inputs){return new{class_type=type,inputs};}
    static object[] Ref(string id,int index){return new object[]{id,index};}
    internal static object Workflow(string model,uint seed){
        return new Dictionary<string,object>{
            {"1",Node("CheckpointLoaderSimple",new{ckpt_name=model})},
            {"2",Node("EmptyLatentImage",new{width=512,height=512,batch_size=1})},
            {"3",Node("CLIPTextEncode",new{clip=Ref("1",1),text="small red ceramic teapot on a white oak table near a bright window, watercolor painting, soft light, no people"})},
            {"4",Node("CLIPTextEncode",new{clip=Ref("1",1),text="text, watermark, people, person, blur"})},
            {"5",Node("KSampler",new{model=Ref("1",0),positive=Ref("3",0),negative=Ref("4",0),latent_image=Ref("2",0),
                seed=seed,steps=8,cfg=6.0,sampler_name="euler",scheduler="normal",denoise=1.0})},
            {"6",Node("VAEDecode",new{samples=Ref("5",0),vae=Ref("1",2)})},
            {"7",Node("SaveImageWebsocket",new{images=Ref("6",0)})}
        };
    }
    internal static byte[] Generate(byte[] packet,CancellationToken token,Action<string> log){
        string model=Model();
        Compute.Require(model!=null&&SocketOutput()&&QueueEmpty());
        Compute.Require(CompatibleDevice());
        string client=Guid.NewGuid().ToString("N");
        using(var ws=new ClientWebSocket()){
            ws.Options.Proxy=null;
            ws.ConnectAsync(new Uri("ws://127.0.0.1:8188/ws?clientId="+client),token).GetAwaiter().GetResult();
            Compute.Require(QueueEmpty()&&FileGpu.Idle());
            token.ThrowIfCancellationRequested();
            var timer=Stopwatch.StartNew();
            var sent=Call("/prompt",new{client_id=client,prompt=Workflow(model,BitConverter.ToUInt32(packet,12))});
            string id=(string)sent["prompt_id"];
            bool output=false,sampled=false;
            byte[] png=null,buffer=new byte[65536];
            log("本机 ComfyUI 已接收固定工作流，正在等待本轮图像。");
            for(int i=0;i<512;i++){
                using(var message=new MemoryStream()){
                    WebSocketReceiveResult r;
                    do{
                        r=ws.ReceiveAsync(new ArraySegment<byte>(buffer),token).GetAwaiter().GetResult();
                        Compute.Require(r.MessageType!=WebSocketMessageType.Close&&message.Length+r.Count<=MaxBytes);
                        message.Write(buffer,0,r.Count);
                    }while(!r.EndOfMessage);
                    if(r.MessageType==WebSocketMessageType.Binary){
                        if(output&&sampled){
                            byte[] raw=message.ToArray();
                            Compute.Require(raw.Length>41&&raw[3]==1&&raw[7]==2&&
                                raw.Skip(8).Take(8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10})&&
                                raw.Skip(24).Take(8).SequenceEqual(new byte[]{0,0,2,0,0,0,2,0}));
                            png=raw.Skip(8).ToArray();
                        }
                        continue;
                    }
                    var evt=Json(message.ToArray());
                    if(!evt.ContainsKey("data")||!(evt["data"] is IDictionary<string,object>))continue;
                    var data=Map(evt["data"]);
                    if(!data.ContainsKey("prompt_id")||Convert.ToString(data["prompt_id"])!=id)continue;
                    var type=(string)evt["type"];
                    if(type=="execution_error"||type=="execution_interrupted")throw new InvalidDataException();
                    if(type=="executing"){
                        var node=Convert.ToString(data["node"]);
                        if(node=="5")sampled=true;
                        output=node=="7";
                    }
                    if(type=="execution_success"&&png!=null){
                        log("已收到 512 × 512 PNG，出图耗时 "+timer.ElapsedMilliseconds+" ms。");
                        return png;
                    }
                }
            }
            throw new TimeoutException();
        }
    }
}
