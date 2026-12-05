// NONCOMPILED loopback IMAP protocol peer. Never imports, relays or contacts an upstream.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
namespace BackendContractTests;
internal sealed class MaillerOwnedImapControlPeer:IAsyncDisposable
{
    private readonly TcpListener listener;private readonly CancellationTokenSource stop=new();private readonly List<Task> clients=[];private readonly Task accepting;
    private int accepted,closed;private string mode="hold";
    internal readonly ConcurrentQueue<Exception> Errors=new();internal int Accepted=>Volatile.Read(ref accepted);internal int Closed=>Volatile.Read(ref closed);
    internal string Mode{set=>Volatile.Write(ref mode,value);}
    internal MaillerOwnedImapControlPeer(int port){if(port<1024||port>65535||port==993)throw new InvalidOperationException("Owned high loopback port required");listener=new(IPAddress.Loopback,port);listener.Start();accepting=Accept();}
    private async Task Accept(){try{while(!stop.IsCancellationRequested){var socket=await listener.AcceptTcpClientAsync(stop.Token);Interlocked.Increment(ref accepted);lock(clients)clients.Add(Handle(socket,Volatile.Read(ref mode)));}}catch(OperationCanceledException)when(stop.IsCancellationRequested){}catch(SocketException)when(stop.IsCancellationRequested){}catch(Exception e){Errors.Enqueue(e);}}
    private async Task Handle(TcpClient socket,string selected){using(socket)using(var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop.Token)){
        deadline.CancelAfter(TimeSpan.FromSeconds(20));var token=deadline.Token;
        try{await using var stream=socket.GetStream();
            if(selected=="hold"){var buffer=new byte[1];var count=await stream.ReadAsync(buffer,token);if(count!=0)throw new InvalidOperationException("IMAP client sent bytes before server greeting");return;}
            using var reader=new StreamReader(stream,Encoding.ASCII,false,4096,true);await using var writer=new StreamWriter(stream,Encoding.ASCII,4096,true){NewLine="\r\n",AutoFlush=true};
            await writer.WriteLineAsync("* OK [CAPABILITY IMAP4rev1] synthetic fixture".AsMemory(),token);
            while(await reader.ReadLineAsync(token) is {} line){if(line.Length>16384)throw new InvalidOperationException("IMAP line too long");var parts=line.Split(' ',3);if(parts.Length<2)throw new InvalidOperationException("Malformed IMAP command");var tag=parts[0];var verb=parts[1].ToUpperInvariant();
                if(verb=="CAPABILITY"){await writer.WriteLineAsync("* CAPABILITY IMAP4rev1".AsMemory(),token);await writer.WriteLineAsync((tag+" OK capability").AsMemory(),token);continue;}
                if(verb=="LOGIN"){if(!line.Contains("fixture-user",StringComparison.Ordinal)||!line.Contains("fixture-password",StringComparison.Ordinal))throw new InvalidOperationException("Only synthetic IMAP credentials permitted");await writer.WriteLineAsync((tag+" NO synthetic authentication rejected").AsMemory(),token);return;}
                throw new InvalidOperationException("Unexpected IMAP verb: "+verb);
            }
        }catch(OperationCanceledException)when(stop.IsCancellationRequested){}catch(Exception e){Errors.Enqueue(e);}finally{Interlocked.Increment(ref closed);}
    }}
    internal async Task WaitAccepted(int count){var until=DateTime.UtcNow.AddSeconds(5);while(Accepted<count&&DateTime.UtcNow<until)await Task.Delay(10);if(Accepted!=count||!Errors.IsEmpty)throw new InvalidOperationException("Expected exactly the controlled IMAP connection");}
    internal async Task WaitClosed(int count){var until=DateTime.UtcNow.AddSeconds(5);while(Closed<count&&DateTime.UtcNow<until)await Task.Delay(10);if(Closed!=count||!Errors.IsEmpty)throw new InvalidOperationException("Controlled IMAP connection did not drain");}
    public async ValueTask DisposeAsync(){stop.Cancel();listener.Stop();await accepting;Task[] pending;lock(clients)pending=clients.ToArray();await Task.WhenAll(pending);stop.Dispose();}
}
