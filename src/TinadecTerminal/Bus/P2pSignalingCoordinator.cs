using System.Collections.Concurrent;

namespace TinadecTerminal.Bus;

public sealed record P2pSessionRecord
{
    public required string SessionId { get; init; }
    public required string PeerNodeId { get; init; }
    public required string SelectedTransport { get; init; } // lan | tailscale | ice | relay
    public required string Ticket { get; init; }
    public required string RemoteEndpoint { get; init; }
    public List<string> IceCandidates { get; } = [];
    public bool Established { get; set; }
}

/// <summary>
/// Data-plane P2P signaling coordinator (`p2p.offer` / `p2p.answer` / `p2p.ice`).
/// Preserves direct encrypted LAN/Tailscale/ICE transport preference (`lan > tailscale > ice > relay`)
/// while control plane remains unified in Denv (04-tinadecterminal-and-network.zh-CN.md §二/§三).
/// </summary>
public sealed class P2pSignalingCoordinator
{
    private static readonly Dictionary<string, int> TransportPriority = new(StringComparer.OrdinalIgnoreCase)
    {
        ["lan"] = 1,
        ["tailscale"] = 2,
        ["ice"] = 3,
        ["relay"] = 4,
    };

    private readonly string _localNodeId;
    private readonly string _localEndpoint;
    private readonly ConcurrentDictionary<string, P2pSessionRecord> _sessions = new(StringComparer.Ordinal);

    public P2pSignalingCoordinator(string localNodeId, string? localEndpoint = null)
    {
        _localNodeId = localNodeId;
        _localEndpoint = string.IsNullOrWhiteSpace(localEndpoint)
            ? $"mtls://{Environment.MachineName.ToLowerInvariant()}:0"
            : localEndpoint;
    }

    public IReadOnlyCollection<P2pSessionRecord> ActiveSessions => _sessions.Values.ToArray();

    public static string SelectPreferredTransport(IEnumerable<string> availableHints)
    {
        return availableHints
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .OrderBy(h => TransportPriority.TryGetValue(h.Trim(), out var rank) ? rank : 99)
            .FirstOrDefault() ?? "relay";
    }

    public P2pSignalPayload HandleOffer(P2pSignalPayload offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        if (string.IsNullOrWhiteSpace(offer.Ticket))
            throw new UnauthorizedAccessException("P2P offer must include a short-lived Denv signaling ticket.");

        var chosen = SelectPreferredTransport([offer.TransportHint, "lan", "tailscale", "ice", "relay"]);
        var record = new P2pSessionRecord
        {
            SessionId = offer.SessionId,
            PeerNodeId = offer.TargetNodeId,
            SelectedTransport = chosen,
            Ticket = offer.Ticket,
            RemoteEndpoint = offer.SdpOrEndpoint,
            Established = true,
        };
        _sessions[offer.SessionId] = record;

        return new P2pSignalPayload
        {
            SessionId = offer.SessionId,
            TargetNodeId = offer.TargetNodeId,
            TransportHint = chosen,
            Ticket = offer.Ticket,
            SdpOrEndpoint = $"{_localEndpoint}?node={_localNodeId}",
        };
    }

    public bool HandleAnswer(P2pSignalPayload answer)
    {
        if (string.IsNullOrWhiteSpace(answer.Ticket))
            return false;

        var record = _sessions.AddOrUpdate(
            answer.SessionId,
            _ => new P2pSessionRecord
            {
                SessionId = answer.SessionId,
                PeerNodeId = answer.TargetNodeId,
                SelectedTransport = SelectPreferredTransport([answer.TransportHint]),
                Ticket = answer.Ticket,
                RemoteEndpoint = answer.SdpOrEndpoint,
                Established = true,
            },
            (_, existing) =>
            {
                existing.Established = true;
                return existing;
            });

        return record.Established;
    }

    public bool HandleIce(P2pSignalPayload ice)
    {
        if (!_sessions.TryGetValue(ice.SessionId, out var session))
            return false;
        lock (session.IceCandidates)
        {
            session.IceCandidates.Add(ice.SdpOrEndpoint);
        }
        return true;
    }
}
