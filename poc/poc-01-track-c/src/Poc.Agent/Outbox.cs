using System.Text.Json;
using Automatos.Poc.Protocol.V1;
using Google.Protobuf;

namespace Automatos.Poc.Agent;

// Results are written here (append + fsync) before they are sent and stay
// until the core acknowledges them, so a result produced during a network
// loss or a core crash is delivered after reconnecting (CA-009.5). This is
// agent-local storage; the agent never touches the platform database (AP-04).
public sealed class Outbox
{
    private sealed record Line(string Op, string Id, string? Payload);

    private readonly string _path;
    private readonly object _gate = new();
    private readonly Dictionary<string, (StepResult Result, long LastSentMs)> _pending = new();

    public Outbox(string path)
    {
        _path = path;
        Load();
    }

    public int Count { get { lock (_gate) return _pending.Count; } }

    public void Put(StepResult r)
    {
        lock (_gate)
        {
            Append(new Line("put", r.ResultId, Convert.ToBase64String(r.ToByteArray())));
            _pending[r.ResultId] = (r, 0);
        }
    }

    public void Ack(string resultId)
    {
        lock (_gate)
        {
            if (_pending.Remove(resultId)) Append(new Line("ack", resultId, null));
        }
    }

    public void DropAttempt(AttemptRef a)
    {
        lock (_gate)
        {
            foreach (var id in _pending.Where(p => Same(p.Value.Result.Attempt, a)).Select(p => p.Key).ToList())
            {
                _pending.Remove(id);
                Append(new Line("ack", id, null));
            }
        }
    }

    public List<AttemptRef> Attempts()
    {
        lock (_gate) return _pending.Values.Select(p => p.Result.Attempt).ToList();
    }

    // Results to (re)send: all on reconnect (olderThanMs = 0), otherwise only
    // those not sent recently.
    public List<StepResult> Due(long nowMs, long olderThanMs)
    {
        lock (_gate)
        {
            var due = _pending.Where(p => nowMs - p.Value.LastSentMs >= olderThanMs).Select(p => p.Value.Result).ToList();
            foreach (var r in due) _pending[r.ResultId] = (r, nowMs);
            return due;
        }
    }

    private static bool Same(AttemptRef x, AttemptRef y) => x.RunId == y.RunId && x.StepKey == y.StepKey && x.Attempt == y.Attempt;

    private void Append(Line line)
    {
        using var fs = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
        var bytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(line) + "\n");
        fs.Write(bytes);
        fs.Flush(flushToDisk: true);
    }

    private void Load()
    {
        if (File.Exists(_path))
        {
            foreach (var text in File.ReadAllLines(_path))
            {
                Line? line;
                try { line = JsonSerializer.Deserialize<Line>(text); }
                catch (JsonException) { continue; } // torn last line after a crash
                if (line is null) continue;
                if (line.Op == "put" && line.Payload is not null)
                    _pending[line.Id] = (StepResult.Parser.ParseFrom(Convert.FromBase64String(line.Payload)), 0);
                else if (line.Op == "ack")
                    _pending.Remove(line.Id);
            }
        }
        // Compact: rewrite only pending entries, atomically.
        var tmp = _path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
        {
            foreach (var (id, p) in _pending)
                fs.Write(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Line("put", id, Convert.ToBase64String(p.Result.ToByteArray()))) + "\n"));
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, _path, overwrite: true);
    }
}
