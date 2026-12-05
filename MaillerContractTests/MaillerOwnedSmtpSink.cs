// Owned loopback SMTP peer: transport dependency, not a fake business service.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
namespace BackendContractTests;
internal sealed class MaillerOwnedSmtpSink:IAsyncDisposable
{
    internal sealed record Receipt(string Mode,string From,string[] Recipients,byte[] Data,bool Accepted,string[] Commands);
    private readonly TcpListener listener;private readonly CancellationTokenSource stop=new();private readonly List<Task> clients=[];private readonly HashSet<string> allowed;
    private readonly Task accepting;private int connections;private string mode="accept";
    internal readonly ConcurrentQueue<Receipt> Receipts=new();internal readonly ConcurrentQueue<Exception> Errors=new();
    internal int Connections=>Volatile.Read(ref connections);
    internal string Mode {set=>Volatile.Write(ref mode,value);}
    internal MaillerOwnedSmtpSink(int port,IEnumerable<string> allowedAddresses){if(port<1024||port>65535)throw new InvalidOperationException("Owned high SMTP port required");allowed=allowedAddresses.ToHashSet(StringComparer.Ordinal);listener=new TcpListener(IPAddress.Loopback,port);listener.Start();accepting=Accept();}
    private async Task Accept(){try{while(!stop.IsCancellationRequested){var socket=await listener.AcceptTcpClientAsync(stop.Token);Interlocked.Increment(ref connections);lock(clients)clients.Add(Handle(socket,Volatile.Read(ref mode)));}}catch(OperationCanceledException)when(stop.IsCancellationRequested){}catch(SocketException)when(stop.IsCancellationRequested){}catch(Exception e){Errors.Enqueue(e);}}
    private async Task Handle(TcpClient socket,string selected)
    {
        using(socket)using(var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop.Token)){
            deadline.CancelAfter(TimeSpan.FromSeconds(15));var token=deadline.Token;
            var from="";var recipients=new List<string>();var commands=new List<string>();byte[] data=[];var accepted=false;var acceptedRecipients=0;
            try{
                await using var stream=socket.GetStream();using var reader=new StreamReader(stream,Encoding.ASCII,false,4096,true);await using var writer=new StreamWriter(stream,Encoding.ASCII,4096,true){NewLine="\r\n",AutoFlush=true};
                await writer.WriteLineAsync("220 fixture.example.test ESMTP".AsMemory(),token);
                if(selected=="disconnect")return;
                while(await reader.ReadLineAsync(token) is { } line){
                    if(line.Length>16384)throw new InvalidOperationException("SMTP command exceeded bounded line length");commands.Add(line);var verb=line.Split(' ',2)[0].ToUpperInvariant();
                    if(verb=="EHLO"||verb=="HELO"){await writer.WriteLineAsync("250 fixture.example.test".AsMemory(),token);continue;}
                    if(verb=="MAIL"){acceptedRecipients=0;from=Address(line);if(!allowed.Contains(from))throw new InvalidOperationException("Unowned SMTP sender");await writer.WriteLineAsync("250 sender accepted".AsMemory(),token);continue;}
                    if(verb=="RCPT"){var address=Address(line);if(!allowed.Contains(address))throw new InvalidOperationException("Unowned SMTP recipient");if(string.IsNullOrEmpty(from))throw new InvalidOperationException("RCPT requires accepted MAIL sender");recipients.Add(address);if(selected!="reject-recipient")acceptedRecipients++;await writer.WriteLineAsync((selected=="reject-recipient"?"550 synthetic recipient rejected":"250 recipient accepted").AsMemory(),token);continue;}
                    if(verb=="DATA"){accepted=false;
                        if(string.IsNullOrEmpty(from)||acceptedRecipients==0)throw new InvalidOperationException("DATA requires MAIL and at least one accepted RCPT");await writer.WriteLineAsync("354 send message".AsMemory(),token);using var payload=new MemoryStream();var terminated=false;
                        while(await reader.ReadLineAsync(token) is { } part){if(part=="."){terminated=true;break;}if(part.Length>16384)throw new InvalidOperationException("SMTP DATA exceeded bounded line length");if(part.StartsWith("..",StringComparison.Ordinal))part=part[1..];var bytes=Encoding.ASCII.GetBytes(part+"\r\n");payload.Write(bytes);if(payload.Length>1024*1024)throw new InvalidOperationException("Synthetic SMTP message exceeded bounded size");}
                        data=payload.ToArray();if(!terminated)throw new InvalidOperationException("Incomplete SMTP DATA: missing dot terminator");accepted=selected!="reject-data";await writer.WriteLineAsync((accepted?"250 queued synthetic":"550 synthetic DATA rejected").AsMemory(),token);continue;
                    }
                    if(verb=="QUIT"){await writer.WriteLineAsync("221 bye".AsMemory(),token);break;}
                    if(verb=="RSET"||verb=="NOOP"){if(verb=="RSET"){from="";acceptedRecipients=0;}await writer.WriteLineAsync("250 ok".AsMemory(),token);continue;}
                    throw new InvalidOperationException("Unexpected SMTP command: "+verb);
                }
            }catch(OperationCanceledException)when(stop.IsCancellationRequested){}catch(Exception e){if(selected!="disconnect")Errors.Enqueue(e);}
            finally{Receipts.Enqueue(new(selected,from,recipients.ToArray(),data,accepted,commands.ToArray()));}
        }
    }
    private static string Address(string line){var start=line.IndexOf('<');var end=line.IndexOf('>',start+1);if(start<0||end<=start)throw new InvalidOperationException("Unexpected SMTP path");return line[(start+1)..end];}
    internal async Task<Receipt> Completed(int prior){var deadline=DateTime.UtcNow.AddSeconds(5);while(Receipts.Count<=prior&&DateTime.UtcNow<deadline)await Task.Delay(10);if(!Errors.IsEmpty)throw new AggregateException(Errors);if(Receipts.Count!=prior+1)throw new InvalidOperationException("Expected exactly one completed SMTP session");return Receipts.ToArray()[prior];}
    public async ValueTask DisposeAsync(){stop.Cancel();listener.Stop();await accepting;Task[] pending;lock(clients)pending=clients.ToArray();await Task.WhenAll(pending);stop.Dispose();}
}


