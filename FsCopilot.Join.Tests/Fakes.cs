namespace FsCopilot.Connection
{
    public class SimClient : IDisposable
    {
        public List<BehaviorControl> Controls = [];
        public IObservable<string> Aircraft => Observable.Never<string>();
        public IObservable<bool> Connected => Observable.Never<bool>();
        public IObservable<bool> WasmReady => Observable.Never<bool>();
        public IObservable<bool> WasmVersionMismatch => Observable.Never<bool>();
        public IObservable<bool> Conflict => Observable.Never<bool>();
        public void SetControl(BehaviorControl c) => Controls.Add(c);
        public IObservable<object> Stream(string name, string units) => Observable.Never<object>();
        public void Dispose() { }
    }
}
namespace FsCopilot.Simulation
{
    public class Coordinator { public void Load(Definitions d) { } }
}
namespace FsCopilot
{
    public class Updater
    {
        public Task<DateTime?> Check(string n, CancellationToken ct) => Task.FromResult<DateTime?>(null);
        public Task<byte[]?> Download(string n, CancellationToken ct) => Task.FromResult<byte[]?>(null);
    }
    public static class UiSounds { public static void Play(string n) { } }
    public static class App { public static string Version => "test"; }
}
