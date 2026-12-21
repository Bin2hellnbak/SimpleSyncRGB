using System.IO.Pipes;
using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
namespace SimpleSyncRGB;

// One bounded message per connection. No TCP, no shell, no paths in the protocol.
sealed class Server(Engine engine)
{
    static readonly string Name="SimpleSyncRGB.v1."+WindowsSession.Id;
    public const string BridgeName=@"Local\SimpleSyncRGB.Bridge.v1";
    public static readonly string EventName=@"Local\SimpleSyncRGB.Changed.v1";
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe,out uint session);
    record Request(string Target,string Body,bool Mirror);
    static readonly JsonSerializerOptions Web=new(JsonSerializerDefaults.Web){MaxDepth=6};
    public Task Run(CancellationToken stop)=>Task.WhenAll(Enumerable.Range(0,6).Select(_=>Listen(stop)));
    async Task Listen(CancellationToken stop)
    {
        while(!stop.IsCancellationRequested) {
            try {
                using var pipe=new NamedPipeServerStream(Name,PipeDirection.InOut,6,PipeTransmissionMode.Message,
                    PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly,8192,8192);
                await pipe.WaitForConnectionAsync(stop);
                if(!GetNamedPipeClientSessionId(pipe.SafePipeHandle,out uint id) || id!=WindowsSession.Id) continue;
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(5000);
                byte[] buffer=new byte[8192];
                int size=await pipe.ReadAsync(buffer,deadline.Token);
                if(!pipe.IsMessageComplete || size==0) continue;
                var req=JsonSerializer.Deserialize<Request>(buffer.AsSpan(0,size),Web);
                if(req?.Body==null || req.Body.Length>2048) continue;
                int status;
                object? state=null;
                try {
                    if(req.Target is "state" or "ready") {
                        if(req.Target=="ready") engine.Ready();
                        state=engine.Snapshot();
                        status=200;
                    } else status=await engine.Command(req.Target,req.Body,req.Mirror,deadline.Token);
                } catch(IOException) {status=409;}
                catch {status=400;}
                await pipe.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(new {status,state},Web),deadline.Token);
            } catch(OperationCanceledException) when(stop.IsCancellationRequested) {return;}
            catch {if(!stop.IsCancellationRequested) await Task.Delay(100);}
        }
    }
}
