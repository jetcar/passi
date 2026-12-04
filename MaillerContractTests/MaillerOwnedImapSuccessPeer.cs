// Deterministic IMAP4rev1 peer. Own loopback transport only.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
namespace BackendContractTests;
internal sealed class MaillerOwnedImapSuccessPeer:IAsyncDisposable
{
    internal sealed record Receipt(string[] Commands,string[] FetchedIds);
    private readonly TcpListener listener;private readonly CancellationTokenSource stop=new();private readonly List<Task> clients=[];private readonly Task accepting;private readonly string run;
    private int accepted,closed;internal readonly ConcurrentQueue<Exception> Errors=new();internal readonly ConcurrentQueue<Receipt> Receipts=new();
    internal int Accepted=>Volatile.Read(ref accepted);internal int Closed=>Volatile.Read(ref closed);
    internal MaillerOwnedImapSuccessPeer(int port,string run){if(port<1024||port>65535||port==993||!Regex.IsMatch(run,"^[a-f0-9]{32}$"))throw new InvalidOperationException("Owned high loopback/run required");this.run=run;listener=new(IPAddress.Loopback,port);listener.Start();accepting=Accept();}
    private async Task Accept(){try{while(!stop.IsCancellationRequested){var socket=await listener.AcceptTcpClientAsync(stop.Token);Interlocked.Increment(ref accepted);lock(clients)clients.Add(Handle(socket));}}catch(OperationCanceledException)when(stop.IsCancellationRequested){}catch(SocketException)when(stop.IsCancellationRequested){}catch(Exception e){Errors.Enqueue(e);}}
    private byte[] Message(int index){var id=run+"-imap-"+(index==1?"a":"b")+"@example.test";
        var headers="From: sender@example.test\r\nTo: recipient@example.test\r\nDate: Thu, 01 Jan 2026 12:00:00 +0000\r\nMessage-Id: <"+id+">\r\nMIME-Version: 1.0\r\n";
        return Encoding.ASCII.GetBytes(index==1?headers+"Subject: Alpha\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nplain alpha\r\n":headers+"Subject: \r\nContent-Type: multipart/alternative; boundary=fixture-boundary\r\n\r\n--fixture-boundary\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nplain beta\r\n--fixture-boundary\r\nContent-Type: text/html; charset=utf-8\r\n\r\n<b>beta</b>\r\n--fixture-boundary--\r\n");
    }
    private async Task Handle(TcpClient socket){using(socket)using(var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop.Token)){
        deadline.CancelAfter(TimeSpan.FromSeconds(30));var token=deadline.Token;var commands=new List<string>();var fetched=new List<string>();var authenticated=false;string? selected=null;
        try{await using var stream=socket.GetStream();using var reader=new StreamReader(stream,Encoding.ASCII,false,4096,true);await using var writer=new StreamWriter(stream,Encoding.ASCII,4096,true){NewLine="\r\n",AutoFlush=true};
            async Task Line(string text)=>await writer.WriteLineAsync(text.AsMemory(),token);
            await Line("* OK [CAPABILITY IMAP4rev1] synthetic fixture");
            while(await reader.ReadLineAsync(token) is {} line){if(line.Length>16384)throw new InvalidOperationException("IMAP command too long");commands.Add(line);var parts=line.Split(' ',3);if(parts.Length<2)throw new InvalidOperationException("Malformed IMAP command");var tag=parts[0];var verb=parts[1].ToUpperInvariant();var args=parts.Length==3?parts[2]:"";
                if(verb=="CAPABILITY"){await Line("* CAPABILITY IMAP4rev1");await Line(tag+" OK capability");continue;}
                if(verb=="LOGIN"){if(!Regex.IsMatch(args,"^\"?fixture-user\"? "+"\"?fixture-password\"?$"))throw new InvalidOperationException("Only synthetic credentials allowed");authenticated=true;await Line(tag+" OK [CAPABILITY IMAP4rev1] authenticated");continue;}
                if(verb=="LOGOUT"){await Line("* BYE synthetic logout");await Line(tag+" OK logout");break;}
                if(!authenticated)throw new InvalidOperationException("IMAP command before LOGIN");
                if(verb=="LIST"){
                    // Strictly bounded names; never silently answer unfamiliar protocol paths.
                    var match=Regex.Match(args,"^\"\" (?:\"([^\"]*)\"|([^ ]+))$");if(!match.Success)throw new InvalidOperationException("Unsupported LIST shape: "+args);var pattern=match.Groups[1].Success?match.Groups[1].Value:match.Groups[2].Value;
                    if(pattern=="")await Line("* LIST (\\Noselect) \"/\" \"\"");
                    else if(pattern is "%" or "*"){await Line("* LIST (\\HasNoChildren) \"/\" \"INBOX\"");await Line("* LIST (\\HasNoChildren) \"/\" \"Archive\"");}
                    else if(pattern.Equals("INBOX",StringComparison.OrdinalIgnoreCase))await Line("* LIST (\\HasNoChildren) \"/\" \"INBOX\"");
                    else if(pattern=="Archive")await Line("* LIST (\\HasNoChildren) \"/\" \"Archive\"");
                    else if(pattern is not "INBOX/%" and not "Archive/%" and not "INBOX/*" and not "Archive/*")throw new InvalidOperationException("Unowned LIST pattern: "+pattern);
                    await Line(tag+" OK list");continue;
                }
                if(verb=="EXAMINE"){
                    selected=args.Trim('"');if(selected is not "INBOX" and not "Archive")throw new InvalidOperationException("Unowned mailbox");var count=selected=="INBOX"?2:1;
                    await Line("* FLAGS (\\Seen)");await Line("* "+count+" EXISTS");await Line("* 0 RECENT");await Line("* OK [UIDVALIDITY 1] valid");await Line("* OK [UIDNEXT "+(count+1)+"] next");await Line(tag+" OK [READ-ONLY] examined");continue;
                }
                if(verb=="UID"&&args.Equals("SEARCH ALL",StringComparison.OrdinalIgnoreCase)){if(selected==null)throw new InvalidOperationException("SEARCH without mailbox");await Line(selected=="INBOX"?"* SEARCH 1 2":"* SEARCH 1");await Line(tag+" OK search");continue;}
                if(verb=="UID"&&args.StartsWith("FETCH ",StringComparison.OrdinalIgnoreCase)){
                    var match=Regex.Match(args,"^FETCH ([12]) \\(BODY\\.PEEK\\[\\]\\)$",RegexOptions.IgnoreCase);if(!match.Success||selected==null)throw new InvalidOperationException("Unsupported FETCH");var uid=int.Parse(match.Groups[1].Value);if(selected=="Archive"&&uid!=1)throw new InvalidOperationException("Unknown owned UID");var bytes=Message(uid);
                    await Line("* "+uid+" FETCH (UID "+uid+" BODY[] {"+bytes.Length+"}");await stream.WriteAsync(bytes,token);await Line(")");await Line(tag+" OK fetched");fetched.Add(selected+":"+uid);continue;
                }
                throw new InvalidOperationException("Unexpected IMAP verb: "+verb);
            }
        }catch(OperationCanceledException)when(stop.IsCancellationRequested){}catch(Exception e){Errors.Enqueue(e);}finally{Receipts.Enqueue(new(commands.ToArray(),fetched.ToArray()));Interlocked.Increment(ref closed);}
    }}
    internal async Task Drained(int connections){var until=DateTime.UtcNow.AddSeconds(5);while(Closed<connections&&DateTime.UtcNow<until)await Task.Delay(10);if(Accepted!=connections||Closed!=connections||!Errors.IsEmpty)throw new InvalidOperationException("Unexpected/incomplete synthetic IMAP sessions");}
    public async ValueTask DisposeAsync(){stop.Cancel();listener.Stop();await accepting;Task[] pending;lock(clients)pending=clients.ToArray();await Task.WhenAll(pending);stop.Dispose();}
}
