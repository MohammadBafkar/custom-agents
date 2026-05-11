using System.Diagnostics;

namespace OneOSAssistant.Agent.Observability;

// Singleton ActivitySource for OneOS. Used by the SendMessage endpoint to
// start a span around the full request, then by orchestrator/workflow code
// for nested spans. Registered as an OpenTelemetry source in Program.cs so
// the AspNetCore instrumentation + this source share one trace id per
// request — surfaced back to the UI in the SSE `start` event.
public static class OneOSTelemetry
{
    public const string SourceName = "OneOSAssistant.Agent";
    public static readonly ActivitySource Source = new(SourceName);
}
