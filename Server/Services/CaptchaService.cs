using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace PeripheralMonitor.Server.Services;

/// <summary>
/// Self-hosted single-use arithmetic CAPTCHA.
/// Tokens are opaque random nonces; answers are never embedded in the token
/// and each challenge is invalidated on its first validation attempt (preventing replay).
/// </summary>
public sealed class CaptchaService
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);
    private const int MaxPendingChallenges = 10_000;

    private readonly ConcurrentDictionary<string, (int Answer, long ExpiryUnix)> _pending = new();

    public record Challenge(string Question, string Token);

    /// <summary>Generate a fresh arithmetic challenge and an opaque single-use token.</summary>
    public Challenge Generate()
    {
        PruneExpired();

        int a = RandomNumberGenerator.GetInt32(1, 10);
        int b = RandomNumberGenerator.GetInt32(1, 10);
        var op = RandomNumberGenerator.GetInt32(0, 2); // 0=+, 1=*
        int answer = op == 0 ? a + b : a * b;
        string q = op == 0 ? $"{a} + {b}" : $"{a} × {b}";

        // Bound memory under flood by evicting if full
        if (_pending.Count >= MaxPendingChallenges)
        {
            foreach (var key in _pending.Keys.Take(1000))
                _pending.TryRemove(key, out _);
        }

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        long expiry = DateTimeOffset.UtcNow.Add(Ttl).ToUnixTimeSeconds();
        _pending[token] = (answer, expiry);

        return new Challenge($"What is {q}?", token);
    }

    /// <summary>
    /// Validate a user's answer against the issued token.
    /// Always consumes the token on first attempt to prevent brute-force or replay.
    /// </summary>
    public bool Validate(string? token, string? answer)
    {
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(answer)) return false;

        // Single-use: remove immediately regardless of whether the answer matches
        if (!_pending.TryRemove(token.Trim(), out var entry)) return false;

        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > entry.ExpiryUnix) return false;
        return int.TryParse(answer.Trim(), out var given) && given == entry.Answer;
    }

    private void PruneExpired()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var kv in _pending)
        {
            if (kv.Value.ExpiryUnix < now)
                _pending.TryRemove(kv.Key, out _);
        }
    }
}
