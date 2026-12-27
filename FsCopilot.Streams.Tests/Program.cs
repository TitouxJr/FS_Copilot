using System.Reflection;
using System.Runtime.InteropServices;
using FsCopilot.Connection;
using FsCopilot.Network;
using FsCopilot.Simulation;
using Serilog.Core;
using Serilog.Events;

var checks = 0;
var failures = 0;
var gate = new object();

void Check(bool condition, string description)
{
    lock (gate)
    {
        ++checks;
        if (condition) Console.WriteLine($"PASS {checks} {description}");
        else
        {
            ++failures;
            Console.WriteLine($"FAIL: {description}");
        }
    }
}

void Summary()
{
    Console.WriteLine(failures == 0
        ? $"PASS {checks} stream checks. Production SimClient/Coordinator code; simulated I/O, no MSFS or network access."
        : $"{failures}/{checks} stream checks failed.");
}

// Last resort: an exception on a background thread still ends with a FAIL line and a summary.
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    Check(false, $"unhandled background exception: {(e.ExceptionObject as Exception)?.GetType().Name}");
    Summary();
    Environment.Exit(1);
};

var logs = new CaptureSink();
Log.Logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(logs).CreateLogger();

void Scenario(string name, Action<Rig> run)
{
    Console.WriteLine($"-- {name}");
    logs.Clear();
    try
    {
        using var rig = new Rig();
        run(rig);
    }
    catch (Exception e)
    {
        Check(false, $"{name}: scenario threw {e.GetType().Name}: {e.Message}");
    }
}

static bool Until(Func<bool> condition)
{
    var watch = Stopwatch.StartNew();
    while (!condition())
    {
        if (watch.Elapsed > TimeSpan.FromSeconds(10)) return false;
        Thread.Sleep(10);
    }
    return true;
}

static string Run(string value, string name) => $"{value} (>{name}, Number)";

// ---- Coordinator: incoming variable updates ----

Scenario("incoming shared variable", rig =>
{
    rig.StartCoordinator("shared:\n  - get: L:SHARED_A\n  - get: L:SHARED_B\n");
    var sent = rig.Producer.Sim.Messages;

    rig.Net.ReceiveUpdate("L:SHARED_A", "1");
    rig.Net.ReceiveUpdate("L:SHARED_A", "BOOM");
    var logged = Until(() => logs.HasError("L:SHARED_A"));
    rig.Net.ReceiveUpdate("L:SHARED_A", "2");
    rig.Net.ReceiveUpdate("L:SHARED_B", "3");
    rig.Net.ReceiveUpdate("L:SHARED_A", "4");

    // Each variable has its own queue, so order is only defined per variable.
    Check(Until(() => sent.Contains(Run("2", "L:SHARED_A")) && sent.Contains(Run("4", "L:SHARED_A"))),
        "incoming shared variable: a throwing update does not stop later updates of the same variable");
    Check(Until(() => sent.Contains(Run("3", "L:SHARED_B"))),
        "incoming shared variable: a throwing update does not stop updates of other variables");
    Check(sent.Where(m => m.Contains("L:SHARED_A"))
            .SequenceEqual([Run("1", "L:SHARED_A"), Run("2", "L:SHARED_A"), Run("4", "L:SHARED_A")])
            && sent.Count == 4,
        "incoming shared variable: all good updates are applied once and in order");
    Check(logged, "incoming shared variable: the skipped update is logged as an error with the variable name");
});

Scenario("incoming master variable, not master", rig =>
{
    rig.StartCoordinator("master:\n  - get: B:MASTER_A\n  - get: B:MASTER_B\n");
    rig.Switch.Join();
    var sent = rig.Producer.Sim.Messages;

    rig.Net.ReceiveUpdate("B:MASTER_A", 1d);
    rig.Net.ReceiveUpdate("B:MASTER_A", 424242d);
    var logged = Until(() => logs.HasError("B:MASTER_A"));
    rig.Net.ReceiveUpdate("B:MASTER_A", 2d);
    rig.Net.ReceiveUpdate("B:MASTER_B", 3d);

    Check(Until(() => sent.Contains("2 (>B:MASTER_A)")),
        "incoming master variable: a throwing update does not stop later updates of the same variable");
    Check(Until(() => sent.Count >= 3) && sent.Count == 3 && sent.Contains("3 (>B:MASTER_B)")
            && sent.Where(m => m.Contains("MASTER_A")).SequenceEqual(["1 (>B:MASTER_A)", "2 (>B:MASTER_A)"]),
        "incoming master variable: all good updates, including other variables, are applied in order");
    Check(logged, "incoming master variable: the skipped update is logged as an error with the variable name");
});

// ---- Coordinator: outgoing variable values ----

Scenario("outgoing shared variable", rig =>
{
    rig.StartCoordinator("shared:\n  - get: L:OUT_A\n");
    var (consumer, id) = rig.Variable("L:OUT_A");

    rig.Net.FailNextSend();
    consumer.EmitObject(id, 1f);
    var attempted = Until(() => rig.Net.Attempts >= 1);
    Check(attempted, "outgoing variable: the first value reaches SendAll");
    var logged = Until(() => logs.HasError("L:OUT_A"));
    consumer.EmitObject(id, 2f);
    consumer.EmitObject(id, 3f);

    Check(Until(() => rig.Net.Sent.Count >= 2) && Rig.UpdateValues(rig.Net.Sent).SequenceEqual([2f, 3f]),
        "outgoing variable: a SendAll that throws once does not stop later values");
    Check(logged, "outgoing variable: the failed send is logged as an error with the variable name");
});

// ---- Coordinator: screen interactions ----

Scenario("outgoing interaction", rig =>
{
    rig.StartCoordinator(null);
    rig.Net.FailNextSend();
    rig.Bus(Rig.InteractJson("A"));
    Check(Until(() => rig.Net.Attempts >= 1), "outgoing interaction: the first interaction reaches SendAll");
    var logged = Until(() => logs.HasError(null));
    rig.Bus(Rig.InteractJson("B"));
    rig.Bus(Rig.InteractJson("C"));

    Check(Until(() => rig.Net.Sent.Count >= 2) && rig.Net.Sent.OfType<Interact>().Select(i => i.Id).SequenceEqual(["B", "C"]),
        "outgoing interaction: a SendAll that throws once does not stop later interactions");
    Check(logged, "outgoing interaction: the failed send is logged as an error");
});

Scenario("incoming interaction", rig =>
{
    rig.StartCoordinator(null);
    rig.Net.Receive(new Interact("screen", "click", "BOOM", null));
    var logged = Until(() => logs.HasError(null));
    rig.Net.Receive(new Interact("screen", "click", "B", null));
    rig.Net.Receive(new Interact("screen", "click", "C", "v"));

    var sent = rig.Producer.Sim.Messages;
    Check(Until(() => sent.Count >= 2) && sent.Count == 2 && sent.First().Contains("\"id\":\"B\"") && sent.Last().Contains("\"id\":\"C\""),
        "incoming interaction: a SetClientData that throws once does not stop later interactions");
    Check(logged, "incoming interaction: the failed interaction is logged as an error");
});

// ---- SimClient: screen messages ----

// A null raw text means there is no message text to report (the item is not a StrMsg).
var badItems = new (string Label, string? HEvent, string? Interaction)[]
{
    ("malformed JSON", "{\"type\":\"hevent\",", "{\"type\":\"interact\","),
    ("JSON that is not an object", "[1]", "[1]"),
    ("lone surrogate", "{\"type\":\"hevent\",\"name\":\"\\ud800\"}",
        "{\"type\":\"interact\",\"instrument\":\"\\ud800\",\"event\":\"click\",\"id\":\"X\"}"),
    ("item that is not a StrMsg", null, null)
};

foreach (var bad in badItems)
{
    Scenario($"H: events, {bad.Label}", rig =>
    {
        var received = 0;
        using var sub = rig.Sim.Stream("H:NAME", "")
            .Subscribe(_ => Interlocked.Increment(ref received), e => Console.WriteLine($"  (stream error {e.GetType().Name})"));
        const string good = "{\"type\":\"hevent\",\"name\":\"NAME\"}";

        rig.Bus(good);
        Check(Until(() => received == 1), $"H: events, {bad.Label}: the event before the bad item is delivered");
        if (bad.HEvent == null) rig.Consumer.EmitClient(rig.BusId, 42);
        else rig.Bus(bad.HEvent);
        rig.Bus(good);

        Check(Until(() => received == 2), $"H: events, {bad.Label}: the event after the bad item is delivered");
        Check(Until(() => logs.HasError(bad.HEvent)),
            $"H: events, {bad.Label}: the bad item is logged as an error{(bad.HEvent == null ? "" : " with the raw message")}");
    });

    Scenario($"interactions, {bad.Label}", rig =>
    {
        var received = new ConcurrentQueue<string>();
        using var sub = rig.Sim.Interactions
            .Subscribe(i => received.Enqueue(i.Id), e => Console.WriteLine($"  (stream error {e.GetType().Name})"));

        rig.Bus(Rig.InteractJson("A"));
        Check(Until(() => received.Count == 1), $"interactions, {bad.Label}: the item before the bad one is delivered");
        if (bad.Interaction == null) rig.Consumer.EmitClient(rig.BusId, 42);
        else rig.Bus(bad.Interaction);
        rig.Bus(Rig.InteractJson("C"));

        Check(Until(() => received.Count >= 2) && received.SequenceEqual(["A", "C"]),
            $"interactions, {bad.Label}: the item after the bad one is delivered");
        Check(Until(() => logs.HasError(bad.Interaction)),
            $"interactions, {bad.Label}: the bad item is logged as an error{(bad.Interaction == null ? "" : " with the raw message")}");
    });
}

// ---- SimClient: other streams ----

Scenario("FSC_READY bad item", rig =>
{
    var ready = false;
    using var sub = rig.Sim.WasmReady.Subscribe(value => ready = value, _ => { });
    var id = rig.Consumer.Sim.ClientData["FSC_READY"];

    rig.Consumer.EmitClient(id, 42);
    rig.Consumer.EmitClient(id, Rig.Message("StrMsg", ("Msg", "1.2")));

    Check(Until(() => Volatile.Read(ref ready)), "FSC_READY: a bad item does not stop WasmReady");
});

Scenario("FSC_VARIABLE bad item", rig =>
{
    var received = new ConcurrentQueue<object>();
    using var sub = rig.Sim.Stream("B:X", "").Subscribe(received.Enqueue, _ => { });
    var id = rig.Consumer.Sim.ClientData["FSC_VARIABLE"];

    rig.Consumer.EmitClient(id, 42);
    rig.Consumer.EmitClient(id, Rig.Message("VarMsg", ("Name", "B:X"), ("Units", "number"), ("Value", 5d)));

    Check(Until(() => received.Contains(5d)), "FSC_VARIABLE: a bad item does not stop the client variable B:X");
});

Scenario("NaN panel id", rig =>
{
    var conflict = false;
    using var sub = rig.Sim.Conflict.Subscribe(value => conflict = value, _ => { });
    var (consumer, id) = rig.Variable("L:YourControlsPanelId");

    consumer.EmitObject(id, float.NaN);
    consumer.EmitObject(id, 1f);

    Check(Until(() => Volatile.Read(ref conflict)), "L:YourControlsPanelId: a NaN value does not stop Conflict");
});

Scenario("SimObjectData bad item", rig =>
{
    var received = new ConcurrentQueue<int>();
    using var registration = rig.Sim.Register<Sample>();
    using var sub = rig.Sim.Stream<Sample>().Subscribe(s => received.Enqueue(s.Number), _ => { });
    var id = rig.Consumer.Sim.Structs[typeof(Sample)];

    rig.Consumer.EmitObject(id, "not a struct");
    rig.Consumer.EmitObject(id, new Sample { Number = 7 });

    Check(Until(() => received.Contains(7)), "SimObjectData: a bad item does not stop Stream<T>()");
});

// ---- Healthy streams ----

Scenario("healthy screen messages", rig =>
{
    var events = 0;
    var interactions = new ConcurrentQueue<Interact>();
    using var h = rig.Sim.Stream("H:NAME", "").Subscribe(_ => Interlocked.Increment(ref events), _ => { });
    using var i = rig.Sim.Interactions.Subscribe(interactions.Enqueue, _ => { });
    var expected = Enumerable.Range(0, 50)
        .Select(n => new Interact("screen", "click", $"id{n}", n % 2 == 0 ? null : $"значение \"{n}\""))
        .ToArray();

    foreach (var item in expected)
    {
        rig.Bus("{\"type\":\"hevent\",\"name\":\"NAME\"}");
        rig.Bus(System.Text.Json.JsonSerializer.Serialize(new
        {
            type = "interact", instrument = item.Instrument, @event = item.Event, id = item.Id, value = item.Value
        }));
    }

    Check(Until(() => interactions.Count >= expected.Length) && interactions.SequenceEqual(expected),
        "healthy interactions arrive unchanged, complete and in order");
    Check(Until(() => Volatile.Read(ref events) >= expected.Length) && events == expected.Length,
        "healthy H: events arrive complete");
    Check(!logs.HasError(null), "healthy screen messages log no error");
});

Scenario("healthy variables", rig =>
{
    rig.StartCoordinator("shared:\n  - get: L:HEALTHY\n");
    var (consumer, id) = rig.Variable("L:HEALTHY");
    var outgoing = Enumerable.Range(1, 50).Select(n => (float)n).ToArray();
    foreach (var value in outgoing) consumer.EmitObject(id, value);

    Check(Until(() => rig.Net.Sent.Count >= outgoing.Length) && Rig.UpdateValues(rig.Net.Sent).SequenceEqual(outgoing.Cast<object>()),
        "healthy outgoing values are sent unchanged, complete and in order");

    var incoming = Enumerable.Range(1, 50).Select(n => n.ToString()).ToArray();
    foreach (var value in incoming) rig.Net.ReceiveUpdate("L:HEALTHY", value);

    Check(Until(() => rig.Producer.Sim.Messages.Count >= incoming.Length) && rig.Producer.Sim.Messages.SequenceEqual(incoming.Select(v => Run(v, "L:HEALTHY"))),
        "healthy incoming values are applied unchanged, complete and in order");
    Check(!logs.HasError(null), "healthy variables log no error");
});

Summary();
Environment.ExitCode = failures == 0 ? 0 : 1;

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct Sample
{
    [SimVar("SAMPLE", "Number", 1)] public int Number;
}

/// <summary>A fresh SimClient, network and (on demand) Coordinator over the simulated I/O.</summary>
internal sealed class Rig : IDisposable
{
    private static int _files;

    private readonly List<IDisposable> _owned = [];
    private readonly SimConnectConsumer[] _consumers;

    public SimClient Sim { get; }
    public TestNetwork Net { get; } = new();
    public MasterSwitch Switch { get; private set; } = null!;
    public SimConnectProducer Producer { get; }
    public SimConnectConsumer Consumer => _consumers[0];
    public uint BusId => Consumer.Sim.ClientData["FSC_BUS_OUT"];

    public Rig()
    {
        SimConnectConsumer.Created.Clear();
        Sim = new SimClient("test");
        _consumers = SimConnectConsumer.Created.ToArray();
        Producer = SimConnectProducer.Last;
    }

    public void StartCoordinator(string? yaml)
    {
        Switch = new MasterSwitch(Sim, Net);
        var coordinator = new Coordinator(Sim, Net, Switch);
        _owned.Add(coordinator);
        _owned.Add(Switch);
        // MasterSwitch announces itself on start; that packet is not part of any scenario.
        Net.Sent.Clear();
        Net.Attempts = 0;
        if (yaml == null) return;

        var name = $"streams_test_{++_files}";
        var folder = Path.Combine(AppContext.BaseDirectory, "Definitions");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, $"{name}.yaml"), yaml);
        coordinator.Load(Definitions.Load(name));
    }

    /// <summary>The consumer and definition id serving a subscribed L: variable.</summary>
    public (SimConnectConsumer, uint) Variable(string name)
    {
        var consumer = _consumers.Single(c => c.Sim.DataDefinitions.ContainsKey(name));
        return (consumer, consumer.Sim.DataDefinitions[name]);
    }

    public void Bus(string json) => Consumer.EmitClient(BusId, Message("StrMsg", ("Msg", json)));

    public static string InteractJson(string id) =>
        $"{{\"type\":\"interact\",\"instrument\":\"screen\",\"event\":\"click\",\"id\":\"{id}\"}}";

    /// <summary>Builds one of SimClient's private message structs.</summary>
    public static object Message(string type, params (string Field, object Value)[] fields)
    {
        var message = Activator.CreateInstance(typeof(SimClient).GetNestedType(type, BindingFlags.NonPublic)!)!;
        foreach (var (field, value) in fields) message.GetType().GetField(field)!.SetValue(message, value);
        return message;
    }

    public static IEnumerable<object> UpdateValues(IEnumerable<object> packets) =>
        packets.Select(p => p.GetType().GetProperty("Value")!.GetValue(p)!);

    public void Dispose()
    {
        foreach (var item in _owned) item.Dispose();
        Sim.Dispose();
    }
}

internal sealed class CaptureSink : ILogEventSink
{
    private readonly ConcurrentQueue<LogEvent> _events = new();

    public void Emit(LogEvent logEvent) => _events.Enqueue(logEvent);

    public void Clear() => _events.Clear();

    /// <summary>Whether an Error or Fatal event exists, mentioning the text (if given) in its message or properties.</summary>
    public bool HasError(string? text) => _events.Any(e =>
        e.Level >= LogEventLevel.Error &&
        (text == null || e.RenderMessage().Contains(text) || e.Properties.Values.Any(v =>
            (v is ScalarValue { Value: string s } ? s : v.ToString()).Contains(text))));
}
