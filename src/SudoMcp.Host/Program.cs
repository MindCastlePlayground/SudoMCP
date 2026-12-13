using System.Text;
using System.Text.Json;
using SudoMcp.Shared;

namespace SudoMcp.Host;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.InputEncoding=new UTF8Encoding(false);Console.OutputEncoding=new UTF8Encoding(false);
        using var stop=new CancellationTokenSource();
        Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;stop.Cancel();};
        try
        {
            if(args.FirstOrDefault()==AdminNames.Probe) return Releases.Running==args.ElementAtOrDefault(1)?0:2;
            if(args.FirstOrDefault()==AdminNames.Update && args.Length==2)
            {
                var reply=await new AdminClient().SendAsync(new(){Op=AdminOp.Update,Id=args[1]},stop.Token);
                if(!reply.Ok || reply.Release is null){Console.Error.WriteLine(reply.Error);return 1;}
                Console.WriteLine($"Activated release {reply.Release}");
                return 0;
            }
            if(args.FirstOrDefault()==Names.Mcp && Releases.Running==Releases.Base && Releases.Current is { } current && current!=Releases.Base)
            {
                var start=new System.Diagnostics.ProcessStartInfo(Releases.Entry(current,Path.GetFileName(Environment.ProcessPath!))){UseShellExecute=false};
                foreach(var arg in args)start.ArgumentList.Add(arg);
                using var child=System.Diagnostics.Process.Start(start)??throw new IOException(Errors.Offline);
                await child.WaitForExitAsync(stop.Token);
                return child.ExitCode;
            }
            if(args.FirstOrDefault() is Names.Broker or AdminNames.Mode) RuntimeLog.Write(args[0],RuntimeLog.Started);
            switch(args.FirstOrDefault())
            {
                case Names.Broker:await new Broker().RunAsync(stop.Token);break;
                case Names.Worker:await new Worker().RunAsync(Value(args,Names.Grant),Value(args,Names.Client)??"agent",int.TryParse(Value(args,Names.Parent),out var parent)?parent:0,stop.Token);break;
                case Names.Mcp:
                    var client = Value(args, Names.Client) ?? "agent";
                    // A shared launcher cannot safely give every connecting application the same grant.
                    if (client == Names.IsolatedClient) client = "stdio-" + Guid.NewGuid().ToString("N");
                    await new Mcp(client, Value(args, Names.DisplayName)).RunAsync(stop.Token);
                    break;
                case Names.Service:ServiceHost.Run();break;
                case AdminNames.Mode:await new AdminHost().RunAsync(stop.Token);break;
                case Names.Control:
                    var req=JsonSerializer.Deserialize<Request>(await Console.In.ReadToEndAsync(),Protocol.Json)??throw new InvalidDataException();
                    Console.WriteLine(JsonSerializer.Serialize(await new BrokerClient().SendAsync(req,stop.Token),Protocol.Json));break;
                default:Console.Error.WriteLine("SudoMcp.Host broker | worker --grant ID | mcp | service | ctl");return 2;
            }
            return 0;
        }
        catch(OperationCanceledException){return 0;}
        catch(Exception ex){RuntimeLog.Write(args.FirstOrDefault()??"",RuntimeLog.Fatal,ex);Console.Error.WriteLine(ex.GetType().Name+": "+ex.Message);return 1;}
    }
    private static string? Value(string[] args,string name){var i=Array.IndexOf(args,name);return i>=0&&i+1<args.Length?args[i+1]:null;}
}
