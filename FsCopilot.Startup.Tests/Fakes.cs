// Stand-ins for everything the linked Program.cs refers to. Nothing here opens a socket.

namespace Avalonia
{
    using Microsoft.Extensions.DependencyInjection;

    public class AppBuilder
    {
        // The registrations passed by Program.cs, captured for the test.
        public Action<IServiceCollection>? Services { get; set; }
        public static AppBuilder Configure<TApp>() => new();
    }
}

namespace Avalonia.Controls
{
    public static class FakeAppBuilderExtensions
    {
        public static AppBuilder UsePlatformDetect(this AppBuilder builder) => builder;
        public static AppBuilder WithInterFont(this AppBuilder builder) => builder;
        public static AppBuilder LogToTrace(this AppBuilder builder) => builder;
        public static void StartWithClassicDesktopLifetime(this AppBuilder builder, string[] args) { }
    }
}

namespace ReactiveUI.Avalonia
{
    using global::Avalonia;

    public static class FakeViewExtensions
    {
        public static AppBuilder RegisterReactiveUIViewsFromEntryAssembly(this AppBuilder builder) => builder;
    }
}

namespace ReactiveUI.Avalonia.Splat
{
    using global::Avalonia;
    using Microsoft.Extensions.DependencyInjection;

    public static class FakeResolverExtensions
    {
        public static AppBuilder UseReactiveUIWithMicrosoftDependencyResolver(this AppBuilder builder,
            Action<IServiceCollection> services, Action<IServiceProvider?>? resolver)
        {
            builder.Services = services;
            return builder;
        }
    }
}

namespace FsCopilot
{
    public class App;

    public sealed class Updater(string baseAddress)
    {
        public string BaseAddress => baseAddress;
    }
}

namespace FsCopilot.Connection
{
    public class SimClient(string appName)
    {
        public string AppName => appName;
    }
}

namespace FsCopilot.Network
{
    public interface INetwork;

    public sealed class HybridNetwork : INetwork
    {
        public static int Created;
        public string Host { get; }
        public string PeerId { get; }
        public string Name { get; }

        public HybridNetwork(string host, string peerId, string name)
        {
            (Host, PeerId, Name) = (host, peerId, name);
            Created++;
        }
    }
}

namespace FsCopilot.Simulation
{
    using Connection;
    using Network;

    public class MasterSwitch(SimClient sim, INetwork net)
    {
        public SimClient Sim => sim;
        public INetwork Net => net;
    }

    public class Coordinator(SimClient sim, INetwork net, MasterSwitch masterSwitch)
    {
        public SimClient Sim => sim;
        public INetwork Net => net;
        public MasterSwitch MasterSwitch => masterSwitch;
    }
}

namespace FsCopilot.ViewModels
{
    using Connection;
    using Network;
    using Simulation;

    public class SetupViewModel(SimClient sim, Updater updater)
    {
        public SimClient Sim => sim;
        public Updater Updater => updater;
    }

    public class MainViewModel(string peerId, string name, INetwork net, SimClient sim,
        MasterSwitch masterSwitch, Coordinator coordinator, Updater updater)
    {
        public string PeerId => peerId;
        public string Name => name;
        public INetwork Net => net;
        public SimClient Sim => sim;
        public MasterSwitch MasterSwitch => masterSwitch;
        public Coordinator Coordinator => coordinator;
        public Updater Updater => updater;
    }

    public class DevelopViewModel(SimClient sim)
    {
        public SimClient Sim => sim;
    }
}
