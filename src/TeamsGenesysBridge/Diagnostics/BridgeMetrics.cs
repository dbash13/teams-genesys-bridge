using System.Diagnostics.Metrics;

namespace TeamsGenesysBridge.Diagnostics;

public sealed class BridgeMetrics : IDisposable
{
    public const string MeterName = "TeamsGenesysBridge";

    private readonly Meter _meter = new(MeterName);
    private readonly Counter<long> _inboundForwarded;
    private readonly Counter<long> _inboundRejected;
    private readonly Counter<long> _inboundFailed;
    private readonly Counter<long> _outboundDelivered;
    private readonly Counter<long> _outboundRejected;
    private readonly Counter<long> _outboundPermanentTeamsErrors;

    public BridgeMetrics()
    {
        _inboundForwarded = _meter.CreateCounter<long>(
            "bridge.inbound.forwarded",
            unit: "{message}",
            description: "Teams messages forwarded to Genesys Cloud.");
        _inboundRejected = _meter.CreateCounter<long>(
            "bridge.inbound.rejected",
            unit: "{message}",
            description: "Inbound Teams messages rejected by isolation or validation guards.");
        _inboundFailed = _meter.CreateCounter<long>(
            "bridge.inbound.failed",
            unit: "{message}",
            description: "Inbound Teams messages that failed delivery to Genesys Cloud.");
        _outboundDelivered = _meter.CreateCounter<long>(
            "bridge.outbound.delivered",
            unit: "{message}",
            description: "Genesys outbound webhook messages delivered proactively to Teams.");
        _outboundRejected = _meter.CreateCounter<long>(
            "bridge.outbound.rejected",
            unit: "{message}",
            description: "Genesys outbound webhooks rejected due to signature, isolation, or correlation errors.");
        _outboundPermanentTeamsErrors = _meter.CreateCounter<long>(
            "bridge.outbound.permanent_teams_error",
            unit: "{message}",
            description: "Genesys outbound webhooks acknowledged after permanent 4xx Teams delivery errors.");
    }

    public void RecordInboundForwarded() => _inboundForwarded.Add(1);
    public void RecordInboundRejected(string reason) => _inboundRejected.Add(1, new KeyValuePair<string, object?>("reason", reason));
    public void RecordInboundFailed() => _inboundFailed.Add(1);
    public void RecordOutboundDelivered() => _outboundDelivered.Add(1);
    public void RecordOutboundRejected(string reason) => _outboundRejected.Add(1, new KeyValuePair<string, object?>("reason", reason));
    public void RecordOutboundPermanentTeamsError(int statusCode) =>
        _outboundPermanentTeamsErrors.Add(1, new KeyValuePair<string, object?>("status_code", statusCode));

    public void Dispose() => _meter.Dispose();
}
