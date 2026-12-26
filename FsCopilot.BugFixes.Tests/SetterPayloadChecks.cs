using System.Reflection;
using FsCopilot.Connection;
using FsCopilot.Simulation;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.FlightSimulator.SimConnect;

/// <summary>
/// Follows a rule from its definition to the SimConnect call. SimConnect takes the payload size from the boxed value,
/// so a value must be converted to the type given to AddToDataDefinition.
/// </summary>
static class SetterPayloadChecks
{
    public static void Run(Action<bool, string> check)
    {
        Writes("A:FUEL TANK LEFT MAIN LEVEL, Percent Over 100", null, 1d, "FUEL TANK LEFT MAIN LEVEL, Percent Over 100", 1d);
        Writes("A:GENERAL ENG THROTTLE LEVER POSITION:1, position 16k", null, -4096.5, "GENERAL ENG THROTTLE LEVER POSITION:1, position 16k", -4096.5);

        // L: variables are received as floats and must not lose precision when written.
        Writes("L:TEST_LEVER, Number", null, 0.7f, "L:TEST_LEVER, Number", 0.7);
        Writes("A:COM ACTIVE FREQUENCY:1, Hz", "(>L:TEST_COM1_HZ)", 134225000d, "L:TEST_COM1_HZ, number", 134225000d);

        Writes("A:LIGHT LANDING, Bool", null, 1, "LIGHT LANDING, Bool", 1);
        Writes("A:LIGHT LANDING, Bool", "(>A:LIGHT LANDING)", 1, "LIGHT LANDING, number", 1d);
        Writes("A:COM VOLUME:1, Percent", null, 50.5, "COM VOLUME:1, Percent", 51);
        Writes("A:AUTOPILOT ALTITUDE LOCK VAR:1, Feet", null, -1500, "AUTOPILOT ALTITUDE LOCK VAR:1, Feet", -1500);
        Writes("A:LIGHT STATES, Mask", null, uint.MaxValue, "LIGHT STATES, Mask", -1); // every bit of a mask is kept

        var integer = Send("A:TEST", "Percent Over 100", 1).Sim.Writes;
        check(integer.Count == 1 && 1d.Equals(integer[0].Payload), "An integer sent to a decimal definition is converted to a double.");

        Triggers(1u, 1);
        Triggers(0x80000000u, 0x80000000); // right-click mouse flag

        check(Send("K:#69632", "", -4096d).Sim.Events.Single().Data[0] == 0xFFFFF000, "A negative event value keeps its bits.");
        check(Send("K:#69632", "", 2147483648f).Sim.Events.Single().Data[0] == 0x80000000, "A float event value keeps its highest bit.");
        check(Send("K:TEST", "", 1d, 2d, 3d, 4d, 5d).Sim.Events.Single().Data.SequenceEqual(new uint[] { 1, 2, 3, 4, 5 }), "Event arguments keep their order.");
        check(Send("B:TEST", "", 1d, 2d).Expressions.SequenceEqual(["1 2 (>B:TEST)"]), "Other variables are sent to the calculator with their values.");

        var producer = new RecordingProducer();
        var setter = NewSetter(producer);
        setter.Set("A:LIGHT LANDING", "Bool", [1d]);
        setter.Set("A:TEST", "Percent Over 100", [0.5]);
        check(producer.Sim.Writes.Select(w => w.Name).SequenceEqual(["LIGHT LANDING, Bool", "TEST, Percent Over 100"]), "Each variable uses its own definition.");

        NotSent("A:ATC ID", "String", 0d);
        NotSent("A:COM VOLUME:1", "Percent", "not a number");
        NotSent("A:COM VOLUME:1", "Percent", double.NaN);
        NotSent("A:COM VOLUME:1", "Percent", 1e12);

        void Writes(string get, string? set, object received, string expectedName, object expected)
        {
            var target = new Definition(false, get, set, null).ParseSet(received, received, out var units, out var values);
            var sent = Send(target, units, values);
            var (name, defined, payload) = sent.Sim.Writes.LastOrDefault();
            check(sent.Sim.Writes.Count == 1 && sent.Expressions.Count == 0, $"{get} = {received} is sent exactly once.");
            check(name == expectedName, $"{get} = {received} is written to '{name}', expected '{expectedName}'.");
            check(payload?.GetType() == SimConnectExtensions.ToClrType(defined), $"{get} = {received} is sent as {payload?.GetType().Name}, its definition is {defined}.");
            check(expected.Equals(payload), $"{get} = {received} is sent as {payload} ({payload?.GetType().Name}), expected {expected} ({expected.GetType().Name}).");
        }

        void Triggers(uint received, uint expected)
        {
            var target = new Definition(true, "K:#69632", null, null).ParseSet(received, received, out var units, out var values);
            var sent = Send(target, units, values);
            var (name, data) = sent.Sim.Events.LastOrDefault();
            check(sent.Sim.Events.Count == 1 && sent.Expressions.Count == 0, $"Custom event with {received} is sent exactly once.");
            check(name == "#69632", $"Custom event with {received} is sent to '{name}', expected '#69632'.");
            check(data?[0] == expected, $"Custom event with {received} carries {data?[0]}, expected {expected}.");
        }

        void NotSent(string name, string units, object value)
        {
            var sent = Send(name, units, value);
            check(sent.Sim.Writes.Count == 0 && sent.Expressions.Count == 0, $"{name}, {units} = {value} cannot be converted and is not sent.");
        }
    }

    private static ISetter NewSetter(RecordingProducer producer) => (ISetter)Activator.CreateInstance(Probe.Value, producer)!;

    private static RecordingProducer Send(string name, string? units, params object[] values)
    {
        var producer = new RecordingProducer();
        NewSetter(producer).Set(name, units, values);
        return producer;
    }

    // SimClient opens real SimConnect connections, so only its production setters are compiled, around a recording producer.
    private static readonly Lazy<Type> Probe = new(() =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Source", "SimClient.cs");
        var setters = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot().DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Where(m => m.Identifier.Text is "SetLVar" or "SetSimVar" or "TransmitKEvent"
                        || m.Identifier.Text == "Set" && m.ParameterList.Parameters.Count == 3);
        var source = $$"""
            #nullable enable
            using System;
            using System.Collections.Concurrent;
            using System.Globalization;
            using System.Linq;
            using System.Reflection;
            using System.Threading;
            using FsCopilot.Connection;
            using Microsoft.FlightSimulator.SimConnect;
            using Serilog;

            public sealed class SetterProbe(RecordingProducer producer) : ISetter
            {
                private enum DEF : uint;
                private enum EVT : uint;
                private enum GRP { DUMMY }

                private readonly RecordingProducer _producer = producer;
                private readonly ConcurrentDictionary<string, DEF> _defs = new();
                private uint _defId = 100;

                private void Execute(string expression) => _producer.Expressions.Add(expression);

                {{string.Concat(setters.Select(m => m.ToFullString()))}}
            }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Distinct().Select(p => MetadataReference.CreateFromFile(p));
        using var image = new MemoryStream();
        var result = CSharpCompilation.Create("SetterProbe", [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(image);
        if (!result.Success) throw new InvalidOperationException(string.Join("\n", result.Diagnostics));
        return Assembly.Load(image.ToArray()).GetType("SetterProbe")!;
    });
}

public interface ISetter
{
    void Set(string name, string? sUnits, object[] values);
}

public sealed class RecordingProducer
{
    public SimConnect Sim { get; } = new();
    public List<string> Expressions { get; } = [];

    public void Configure(Action<SimConnect> configure, Action<SimConnect> deconfigure) => configure(Sim);

    public void Post(Action<SimConnect> action) => action(Sim);
}
