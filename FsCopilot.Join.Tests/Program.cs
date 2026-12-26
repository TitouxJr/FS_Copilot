using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using FsCopilot;
using FsCopilot.Connection;
using FsCopilot.Network;
using FsCopilot.Simulation;
using FsCopilot.ViewModels;
using ReactiveUI;

var timeout = TimeSpan.FromSeconds(5);
var checks = 0;
var failures = 0;

RxApp.MainThreadScheduler = ImmediateScheduler.Instance;
foreach (var outcome in new ConnectionResult?[] { ConnectionResult.Success, ConnectionResult.Failed, ConnectionResult.Rejected, null })
foreach (var startSlave in new[] { false, true })
{
    var name = $"{outcome?.ToString() ?? "Exception"} from {Role(!startSlave)}";
    try
    {
        // Task.Run so that the outer timeout also covers code that blocks synchronously.
        await Task.Run(() => RunCase(name, outcome, startSlave)).WaitAsync(timeout * 3);
    }
    catch (Exception e)
    {
        Fail(name, "case", "completion", $"{e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}");
    }
}

if (failures == 0) Console.WriteLine($"PASS {checks}");
Environment.Exit(failures == 0 ? 0 : 1);

async Task RunCase(string name, ConnectionResult? outcome, bool startSlave)
{
    var net = new FakeNetwork();
    using var sim = new SimClient();
    using var master = new MasterSwitch(sim, net);
    using var vm = new MainViewModel("SELF0000", "me", net, sim, master, new Coordinator(), new Updater());
    if (startSlave) master.Join();
    net.Sent.Clear();
    sim.Controls.Clear();
    var startRole = Role(!startSlave);
    Check(name, "role before", startRole, Role(master.IsMaster));

    vm.ConnectionCode = "ABCD1234";
    using var _ = vm.JoinCommand.ThrownExceptions.Subscribe(_ => { });
    var run = vm.JoinCommand.Execute().Materialize().ToTask();

    await net.Called.Task.WaitAsync(timeout);
    Check(name, "role during", startRole, Role(master.IsMaster));
    Check(name, "packets during", "[]", List(net.Sent));
    Check(name, "controls during", "[]", List(sim.Controls));
    Check(name, "busy during", true, vm.IsBusy);
    Check(name, "error message during", "''", $"'{vm.ErrorMessage}'");

    if (outcome is { } result) net.Result.SetResult(result);
    else net.Result.SetException(new InvalidOperationException("x"));
    var done = await run.WaitAsync(timeout);

    var success = outcome == ConnectionResult.Success;
    var message = outcome switch
    {
        ConnectionResult.Failed => "Failed to connect.",
        ConnectionResult.Rejected => "Both sides must use the same FS Copilot version.",
        _ => ""
    };
    Check(name, "role after", success ? Role(false) : startRole, Role(master.IsMaster));
    Check(name, "packets after", "[]", List(net.Sent));
    Check(name, "controls after", success ? $"[{BehaviorControl.Slave}]" : "[]", List(sim.Controls));
    Check(name, "error message after", $"'{message}'", $"'{vm.ErrorMessage}'");
    Check(name, "busy after", false, vm.IsBusy);
    Check(name, "command error", outcome is null ? nameof(InvalidOperationException) : "none",
        done.Exception?.GetType().Name ?? "none");
}

void Check<T>(string name, string check, T expected, T actual)
{
    checks++;
    if (!EqualityComparer<T>.Default.Equals(expected, actual)) Fail(name, check, expected, actual);
}

void Fail<T>(string name, string check, T expected, T actual)
{
    failures++;
    Console.WriteLine($"FAIL: {name}: {check} expected {expected} got {actual}");
}

static string Role(bool isMaster) => isMaster ? "master" : "slave";

static string List<T>(IEnumerable<T> items) => $"[{string.Join(",", items)}]";

sealed class FakeNetwork : INetwork
{
    public TaskCompletionSource Called = new();
    public TaskCompletionSource<ConnectionResult> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public List<string> Sent = [];
    public IObservable<ICollection<Peer>> Peers => Observable.Never<ICollection<Peer>>();
    public Task<ConnectionResult> Connect(string target, CancellationToken ct) { Called.TrySetResult(); return Result.Task; }
    public void Disconnect() { }
    public void SendAll<T>(T packet, bool unreliable = false) where T : notnull => Sent.Add(typeof(T).Name);
    public void RegisterPacket<T, TCodec>() where T : notnull where TCodec : IPacketCodec<T>, new() { }
    public IObservable<T> Stream<T>() => Observable.Never<T>();
}
