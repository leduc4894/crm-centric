using System.Collections.Concurrent;
using Npgsql;

namespace Platform.Infrastructure.Integrations;

// Test-only aggregate counters: no body, identifiers, exception messages or credentials.
internal static class DirectInboxPhaseTrace
{
    private sealed class Counts { internal int Started, Finished, Failed; }
    private static readonly ConcurrentDictionary<string,Counts> Phases=new();
    private static readonly ConcurrentDictionary<string,int> Errors=new();
    internal static void Reset(){Phases.Clear();Errors.Clear();}
    internal static string Snapshot()=>string.Join(';',Phases.OrderBy(x=>x.Key).Select(x=>$"{x.Key}:{x.Value.Started}/{x.Value.Finished}/{x.Value.Failed}"))+";errors="+string.Join(',',Errors.OrderBy(x=>x.Key).Select(x=>$"{x.Key}:{x.Value}"));
    private static void Error(Counts c,Exception e){Interlocked.Increment(ref c.Failed);var code=e is PostgresException p?"sqlstate-"+p.SqlState:e.GetType().Name;
        var frame=new System.Diagnostics.StackTrace(e).GetFrames()?.Select(f=>f.GetMethod()).FirstOrDefault(m=>m?.DeclaringType?.Namespace?.StartsWith("Npgsql",StringComparison.Ordinal)==true);
        if(frame is not null)code+="@"+frame.DeclaringType!.Name+"."+frame.Name;
        if(e.InnerException is not null)code+="_inner-"+e.InnerException.GetType().Name;
        Errors.AddOrUpdate(code,1,(_,n)=>n+1);}
    internal static async Task<T> Await<T>(string phase,Func<Task<T>> action)
    {var c=Phases.GetOrAdd(phase,_=>new());Interlocked.Increment(ref c.Started);try{return await action();}catch(Exception e){Error(c,e);throw;}finally{Interlocked.Increment(ref c.Finished);}}
    internal static async Task Await(string phase,Func<Task> action)
    {var c=Phases.GetOrAdd(phase,_=>new());Interlocked.Increment(ref c.Started);try{await action();}catch(Exception e){Error(c,e);throw;}finally{Interlocked.Increment(ref c.Finished);}}
    internal static T Run<T>(string phase,Func<T> action)
    {var c=Phases.GetOrAdd(phase,_=>new());Interlocked.Increment(ref c.Started);try{return action();}catch(Exception e){Error(c,e);throw;}finally{Interlocked.Increment(ref c.Finished);}}
}
