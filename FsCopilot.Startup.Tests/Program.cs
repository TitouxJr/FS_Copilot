using FsCopilot.Network;
using FsCopilot.ViewModels;
using Microsoft.Extensions.DependencyInjection;

static class StartupTests
{
    private static int _checks;
    private static int _failures;

    private static int Main()
    {
        using (var app = Start())
        {
            Check("no network before the main view model", () =>
            {
                app.GetRequiredService<SetupViewModel>();
                Expect("networks created", 0, HybridNetwork.Created);
            });
            Check("main view model creates one network", () =>
            {
                app.GetRequiredService<MainViewModel>();
                Expect("networks created", 1, HybridNetwork.Created);
            });
            Check("network is shared", () =>
            {
                var net = app.GetRequiredService<INetwork>();
                var vm = app.GetRequiredService<MainViewModel>();
                Same("second resolve", net, app.GetRequiredService<INetwork>());
                Same("MainViewModel", net, vm.Net);
                Same("MasterSwitch", net, vm.MasterSwitch.Net);
                Same("Coordinator", net, vm.Coordinator.Net);
            });
        }

        Check("no network with --dev", () =>
        {
            using var app = Start("--dev");
            app.GetRequiredService<SetupViewModel>();
            app.GetRequiredService<DevelopViewModel>();
            Expect("networks created", 0, HybridNetwork.Created);
        });

        if (_failures == 0) Console.WriteLine($"PASS {_checks}");
        return _failures == 0 ? 0 : 1;
    }

    // Applies the registrations of the real Program.cs to a real container.
    private static ServiceProvider Start(params string[] args)
    {
        HybridNetwork.Created = 0;
        var services = new ServiceCollection();
        FsCopilot.Program.BuildAvaloniaApp(args).Services!(services);
        return services.BuildServiceProvider();
    }

    private static void Check(string name, Action check)
    {
        _checks++;
        try
        {
            check();
        }
        catch (Exception e)
        {
            _failures++;
            Console.WriteLine($"FAIL: {name}: {e.Message.ReplaceLineEndings(" ")}");
        }
    }

    private static void Expect(string what, int expected, int actual)
    {
        if (expected != actual) throw new Exception($"{what} expected {expected} got {actual}");
    }

    private static void Same(string what, INetwork expected, INetwork actual)
    {
        if (!ReferenceEquals(expected, actual)) throw new Exception($"{what} got another network instance");
    }
}
