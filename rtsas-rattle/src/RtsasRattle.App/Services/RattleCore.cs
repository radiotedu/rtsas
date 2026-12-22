using System.Text;
using Wasmtime;

namespace RtsasRattle.Services;

public sealed class RattleRuleException : Exception
{
    public RattleRuleException(string message) : base(message) { }
}

public sealed class RattleTransportException : Exception
{
    public RattleTransportException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// In-process host for the Rattle-compiled decision core (WebAssembly).
/// The Rattle core is pure: this host supplies stdin/stdout, stderr and the
/// three numeric Rattle runtime intrinsics. A dedicated thread runs the
/// compiled _start entry point; requests are exchanged line by line.
/// </summary>
public sealed class RattleCore : IDisposable
{
    private readonly Engine _engine;
    private readonly Module _module;
    private readonly Linker _linker;
    private readonly Store _store;
    private readonly Instance _instance;
    private readonly Func<int> _start;
    private readonly Thread _thread;

    private readonly object _sync = new();
    private readonly object _requestLock = new();
    private readonly Queue<byte> _input = new();
    private readonly Queue<string> _output = new();
    private readonly List<byte> _pendingOutput = new();
    private readonly List<byte> _stderr = new();
    private bool _stop;
    private bool _completed;
    private bool _faulted;
    private Exception? _failure;

    public RattleCore(byte[] wasm)
    {
        _engine = new Engine();
        _module = Module.FromBytes(_engine, "rtsas-rattle-core", wasm);
        _linker = new Linker(_engine);
        _store = new Store(_engine);

        _linker.DefineFunction("rattle", "abort", (CallerAction<int>)((caller, kind) =>
            throw new RattleTransportException($"Rattle core aborted ({kind})")));

        _linker.DefineFunction("rattle", "trap", (CallerAction<int, int>)((caller, ptr, size) =>
        {
            var text = Encoding.UTF8.GetString(ReadMemory(caller, ptr, size));
            throw new RattleTransportException("Rattle core trap: " + text);
        }));

        _linker.DefineFunction("rattle", "remainder", (CallerFunc<double, double, double>)((caller, a, b) => a % b));
        _linker.DefineFunction("sys", "write", (CallerFunc<long, long, long, long>)((caller, fd, ptr, size) => Write(caller, fd, ptr, size)));
        _linker.DefineFunction("sys", "report", (CallerFunc<long, long, long>)((caller, ptr, size) => Write(caller, 2, ptr, size)));
        _linker.DefineFunction("sys", "read", (CallerFunc<long, long, long, long>)((caller, fd, ptr, size) => Read(caller, fd, ptr, size)));

        _instance = _linker.Instantiate(_store, _module);
        _start = _instance.GetFunction<int>("_start")
            ?? throw new RattleTransportException("Rattle core has no _start export");

        _thread = new Thread(RunCore)
        {
            IsBackground = true,
            Name = "RTSAS Rattle core"
        };
        _thread.Start();
    }

    private static byte[] ReadMemory(Caller caller, long ptr, long size)
    {
        if (ptr < 0 || size < 0 || size > 8 * 1024 * 1024)
            throw new RattleTransportException("Rattle core memory range is invalid");
        var memory = caller.GetMemory("memory")
            ?? throw new RattleTransportException("Rattle core has no memory export");
        return memory.GetSpan(ptr, (int)size).ToArray();
    }

    private void RunCore()
    {
        try
        {
            _start();
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                _failure = ex;
            }
        }
        finally
        {
            lock (_sync)
            {
                _completed = true;
                Monitor.PulseAll(_sync);
            }
        }
    }

    private long Write(Caller caller, long fd, long ptr, long size)
    {
        if (size < 0 || size > 4 * 1024 * 1024)
            return -22;
        var bytes = ReadMemory(caller, ptr, size);
        lock (_sync)
        {
            if (fd == 1)
            {
                foreach (var b in bytes)
                {
                    if (b == (byte)'\n')
                    {
                        _output.Enqueue(Encoding.UTF8.GetString(_pendingOutput.ToArray()).TrimEnd('\r'));
                        _pendingOutput.Clear();
                    }
                    else
                    {
                        _pendingOutput.Add(b);
                    }
                }
                Monitor.PulseAll(_sync);
            }
            else
            {
                _stderr.AddRange(bytes);
                if (_stderr.Count > 65536)
                    _stderr.RemoveRange(0, _stderr.Count - 32768);
            }
        }
        return size;
    }

    private long Read(Caller caller, long fd, long ptr, long size)
    {
        if (fd != 0)
            return -9;
        if (size <= 0)
            return 0;
        lock (_sync)
        {
            while (_input.Count == 0 && !_stop && !_completed)
                Monitor.Wait(_sync);
            if (_input.Count == 0)
                return 0;
            var count = (int)Math.Min(size, _input.Count);
            var memory = caller.GetMemory("memory")
                ?? throw new RattleTransportException("Rattle core has no memory export");
            var destination = memory.GetSpan(ptr, count);
            for (var i = 0; i < count; i++)
                destination[i] = _input.Dequeue();
            return count;
        }
    }

    public string Invoke(string request, int timeoutMs = 4000)
    {
        // Monitor.Wait below releases _sync, so _sync alone cannot keep two
        // callers from enqueueing requests at once. Hold a dedicated gate for
        // the entire request/response exchange to keep responses paired with
        // the request that produced them.
        lock (_requestLock)
        {
            lock (_sync)
            {
                if (_faulted)
                    throw new RattleTransportException("Rattle core was reset after a timeout");
                if (_completed)
                    throw new RattleTransportException("Rattle core stopped", _failure);

                foreach (var b in Encoding.UTF8.GetBytes(request + "\n"))
                    _input.Enqueue(b);
                Monitor.PulseAll(_sync);

                var deadline = Environment.TickCount64 + timeoutMs;
                while (_output.Count == 0 && !_completed)
                {
                    var remaining = deadline - Environment.TickCount64;
                    if (remaining <= 0)
                    {
                        _faulted = true;
                        throw new RattleTransportException("Rattle core request timed out");
                    }
                    Monitor.Wait(_sync, (int)Math.Min(remaining, int.MaxValue));
                }

                if (_output.Count > 0)
                    return _output.Dequeue();
                throw new RattleTransportException("Rattle core stopped", _failure);
            }
        }
    }

    public string Stderr
    {
        get
        {
            lock (_sync)
                return Encoding.UTF8.GetString(_stderr.ToArray());
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _stop = true;
            Monitor.PulseAll(_sync);
        }
        var exited = _thread.Join(2000);
        if (!exited)
            return;
        try { _store.Dispose(); } catch { }
        try { _linker.Dispose(); } catch { }
        try { _module.Dispose(); } catch { }
        try { _engine.Dispose(); } catch { }
    }
}
