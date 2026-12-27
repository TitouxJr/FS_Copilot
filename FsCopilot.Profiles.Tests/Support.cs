// Stubs for what the two linked production files need, plus shared test helpers.
namespace Avalonia.Platform {}

namespace FsCopilot
{
    public sealed record ProfileFile(string RelativePath, byte[] Content);
}

namespace FsCopilot.Profiles.Tests
{
    using Serilog.Core;
    using Serilog.Events;

    internal sealed class MemorySink : ILogEventSink
    {
        private readonly List<LogEvent> _events = [];

        public void Emit(LogEvent logEvent) { lock (_events) _events.Add(logEvent); }

        /// Returns the events captured since the previous call.
        public LogEvent[] Drain()
        {
            lock (_events)
            {
                var drained = _events.ToArray();
                _events.Clear();
                return drained;
            }
        }

        public static MemorySink Install()
        {
            var sink = new MemorySink();
            Log.Logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
            return sink;
        }
    }

    internal static class TempBase
    {
        /// Redirects AppContext.BaseDirectory, which the production code reads its folders from.
        public static void Use(string directory) =>
            AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", directory + Path.DirectorySeparatorChar);
    }
}
