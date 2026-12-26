using TinadecTerminal.Security;

namespace TinadecTerminal.Bus;

/// <summary>Keep decision acknowledgements across reconnects for Denv's maximum gate TTL.</summary>
internal sealed class GateReplayLog
{
    // Denv rejects gate TTLs above 24h. Keep every decision for that whole window.
    private readonly long _maxAgeMs;
    private readonly Func<long> _clock;
    private readonly Dictionary<(string Gate, string Key), (string Nonce, string Decision)> _entries = new();
    private readonly Queue<((string Gate, string Key) Key, long Timestamp)> _order = new();

    public GateReplayLog() : this(24 * 60 * 60 * 1000, null)
    {
    }

    internal GateReplayLog(long maxAgeMs, Func<long>? clock)
    {
        _maxAgeMs = maxAgeMs;
        _clock = clock ?? (() => Environment.TickCount64);
    }

    public string? Apply(InteractionGateDecidedPayload decision, TaskCompletionSource<InteractionGateDecidedPayload>? pending,
        string? nonce, long expiresAt)
    {
        lock (_entries)
        {
            var now = _clock();
            while (_order.TryPeek(out var oldest) && now - oldest.Timestamp >= _maxAgeMs)
                _entries.Remove(_order.Dequeue().Key);

            var key = (decision.GateId, decision.IdempotencyKey);
            if (_entries.TryGetValue(key, out var prior))
                return prior.Decision == decision.Decision && SecurityGuards.VerifyTokenConstantTime(prior.Nonce, decision.Nonce)
                    ? null : "gate_replay_mismatch";

            if (pending is null || pending.Task.IsCompleted) return "gate_not_found";
            if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= expiresAt)
            {
                pending.TrySetException(new TimeoutException("Gate expired before decision."));
                return "gate_expired";
            }
            if (!SecurityGuards.VerifyTokenConstantTime(nonce, decision.Nonce)) return "gate_nonce_mismatch";
            if (decision.Decision is not ("approved" or "rejected" or "answered" or "expired")) return "invalid_gate_decision";
            if (!pending.TrySetResult(decision)) return "gate_not_found";

            _entries.Add(key, (decision.Nonce, decision.Decision));
            _order.Enqueue((key, now));
            return null;
        }
    }
}
