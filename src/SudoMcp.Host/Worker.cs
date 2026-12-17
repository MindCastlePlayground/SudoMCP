using System.Diagnostics;
using SudoMcp.Shared;
using SudoMcp.Execution;

namespace SudoMcp.Host;

internal sealed class Worker
{
    private readonly BrokerClient client=new();
    public async Task RunAsync(string? grant,string name,int parent,CancellationToken stop)
    {
        await using var executor=new Executor();
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(stop);
        var running=new Dictionary<string,(Task Work,CancellationTokenSource Stop)>();
        var session=Process.GetCurrentProcess().SessionId;
        var sessionStamp=SessionLife.Stamp(session);
        var draining=false;
        var offline=false;
        try
        {
            while(!lifetime.IsCancellationRequested)
            {
                if(parent>0&&!Alive(parent))break;
                if(sessionStamp!=0&&SessionLife.Stamp(session)!=sessionStamp)break;
                foreach(var id in running.Where(x=>x.Value.Work.IsCompleted).Select(x=>x.Key).ToArray()){await running[id].Work;running[id].Stop.Dispose();running.Remove(id);}
                try
                {
                    foreach(var item in running)
                    {
                        var pulse=await client.SendAsync(new(){Op=Ops.WorkerNext,Id=grant??"",Client=name,TaskId=item.Key},lifetime.Token);
                        if(!pulse.Ok||pulse.Cancel)item.Value.Stop.Cancel();
                    }
                    if(!draining && running.Count<4)
                    {
                        var response=await client.SendAsync(new(){Op=Ops.WorkerNext,Id=grant??"",Client=name,
                            RunningIds=[..running.Keys],PollStamp=Stopwatch.GetTimestamp()},lifetime.Token);
                        if(!response.Ok)draining=true;
                        else if(response.Job is { } job)
                        {
                            var ct=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                            running[job.Id]=(Execute(executor,job,ct.Token,lifetime.Token),ct);
                        }
                    }
                    if(draining && running.Count==0)break;
                }
                catch(Exception ex) when(Transport(ex,lifetime.Token))
                {
                    // Re-check parent and login before reconnecting. Never re-run a command.
                    if(!offline)RuntimeLog.Write(Names.Worker,RuntimeLog.Offline,ex);
                    offline=true;
                    await Task.Delay(750,lifetime.Token);
                    continue;
                }
                if(offline){RuntimeLog.Write(Names.Worker,RuntimeLog.Reconnected);offline=false;}
                await Task.Delay(running.Count==0 && grant is null ? 750 : 250,lifetime.Token);
            }
        }
        finally
        {
            lifetime.Cancel();
            foreach(var item in running.Values)item.Stop.Cancel();
            try{await Task.WhenAll(running.Values.Select(t=>t.Work));}catch(Exception){}
            foreach(var item in running.Values)item.Stop.Dispose();
        }
    }
    private static bool Transport(Exception ex,CancellationToken ct)=>
        !ct.IsCancellationRequested && ex is IOException or TimeoutException or OperationCanceledException;
    private async Task Execute(Executor executor,JobInfo job,CancellationToken ct,CancellationToken lifetime)
    {
        ExecutionResult result;
        try
        {
            if(job.Run.Code==SessionCommands.Reset&&job.Run.Session is not null){await executor.ResetAsync(job.Run.Session);result=new(){Output="session_reset"};}
            else if(job.Run.Code==SessionCommands.Close&&job.Run.Session is not null){await executor.CloseAsync(job.Run.Session);result=new(){Output="session_closed"};}
            else result=await executor.RunAsync(job.Run,ct);
        }
        catch(OperationCanceledException){result=new(){Cancelled=true,ExitCode=-1};}
        catch(Exception ex){result=new(){ExitCode=-1,Error=ex.GetType().Name};}
        // Only retry reporting the same result. A broker that already accepted
        // it or restarted rejects this job, so no command is submitted again.
        var report=new Request{Op=Ops.WorkerResult,Id=job.Id,Result=result};
        while(!lifetime.IsCancellationRequested)
        {
            try{await client.SendAsync(report,lifetime);return;}
            catch(Exception ex) when(Transport(ex,lifetime)){await Task.Delay(750,lifetime);}
        }
    }
    private static bool Alive(int pid){try{using var process=Process.GetProcessById(pid);return !process.HasExited;}catch(ArgumentException){return false;}}
}
internal static class SessionCommands
{
    public const string Reset="#sudomcp:session_reset",Close="#sudomcp:session_close";
}
