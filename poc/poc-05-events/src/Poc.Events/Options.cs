namespace Poc.Events;

/// <summary>Command-line options of the PoC-05 host. Defaults are the provisional values of ADR-009 (Q-09.6).</summary>
public sealed class Options
{
    public string Web = "web";
    public string Db = "poc05.db";
    public int TlsPort = 5443;
    public int HttpPort = 5080;
    public bool Control;

    // Channel limits (Q-09.6).
    public int HeartbeatSeconds = 15;
    public int BufferEvents = 10_000;
    public int BufferMinutes = 10;
    public int QueuePerStream = 1_000;
    public int MaxStreamsPerIdentity = 8;
    public int MaxStreamsTotal = 200;
    public int WriteTimeoutSeconds = 30;
    public int SessionIdleSeconds = 900;

    // Live logs (Q-09.4).
    public int LogBatchMs = 250;
    public int LogMaxLineChars = 8_192;
    public int LogMaxLinesPerSecond = 500;

    // Simulated load (RNF-014 mixed profile, compressed in time).
    public bool Generator = true;
    public int Concurrency = 20;
    public int Burst = 200;
    public int TriggersPerMinute = 120;
    public int StepsMin = 3, StepsMax = 12;
    public int StepMsMin = 500, StepMsMax = 3_000;
    public double AttemptFailure = 0.05;
    public int LogLinesPerSecond = 5;
    public int Seed = 5;

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => args[++i];
            int NextInt() => int.Parse(Next());
            switch (args[i])
            {
                case "--web": o.Web = Next(); break;
                case "--db": o.Db = Next(); break;
                case "--tls-port": o.TlsPort = NextInt(); break;
                case "--http-port": o.HttpPort = NextInt(); break;
                case "--control": o.Control = true; break;
                case "--heartbeat": o.HeartbeatSeconds = NextInt(); break;
                case "--buffer-events": o.BufferEvents = NextInt(); break;
                case "--buffer-minutes": o.BufferMinutes = NextInt(); break;
                case "--queue": o.QueuePerStream = NextInt(); break;
                case "--max-per-identity": o.MaxStreamsPerIdentity = NextInt(); break;
                case "--max-total": o.MaxStreamsTotal = NextInt(); break;
                case "--write-timeout": o.WriteTimeoutSeconds = NextInt(); break;
                case "--session-idle": o.SessionIdleSeconds = NextInt(); break;
                case "--log-batch-ms": o.LogBatchMs = NextInt(); break;
                case "--log-max-line": o.LogMaxLineChars = NextInt(); break;
                case "--log-max-rate": o.LogMaxLinesPerSecond = NextInt(); break;
                case "--no-generator": o.Generator = false; break;
                case "--concurrency": o.Concurrency = NextInt(); break;
                case "--burst": o.Burst = NextInt(); break;
                case "--rate": o.TriggersPerMinute = NextInt(); break;
                case "--step-ms": o.StepMsMin = NextInt(); o.StepMsMax = NextInt(); break;
                case "--log-lines": o.LogLinesPerSecond = NextInt(); break;
                case "--seed": o.Seed = NextInt(); break;
                default: throw new ArgumentException($"unknown option {args[i]}");
            }
        }
        return o;
    }
}
