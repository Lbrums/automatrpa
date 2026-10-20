using Automatos.Poc.Agent;
using Automatos.Poc.Common;

Log.Component = "agent";
var options = AgentOptions.FromArgs(new Args(args));
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
await new Agent(options).RunAsync(cts.Token);
