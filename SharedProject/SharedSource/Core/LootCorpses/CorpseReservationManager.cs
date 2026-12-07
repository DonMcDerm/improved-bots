using System;
using System.Collections.Generic;

namespace ImprovedBots.Core.LootCorpses;

/// <summary>
/// Thread-safe, TTL-backed reservation table for corpse characters so multiple looting bots split targets.
/// </summary>
public sealed class CorpseReservationManager
{
    public const double DefaultTtlSeconds = 60.0;

    private readonly record struct Reservation(ushort BotId, double ExpiresAt);

    private readonly object _lock = new();
    private readonly Dictionary<ushort, Reservation> _reservations = new();

    public bool TryReserve(ushort corpseId, ushort botId, double now, double ttl = DefaultTtlSeconds)
    {
        lock (_lock)
        {
            if (_reservations.TryGetValue(corpseId, out var existing) &&
                existing.ExpiresAt > now &&
                existing.BotId != botId)
            {
                return false;
            }

            _reservations[corpseId] = new Reservation(botId, now + ttl);
            return true;
        }
    }

    public void Renew(ushort corpseId, ushort botId, double now, double ttl = DefaultTtlSeconds)
    {
        lock (_lock)
        {
            if (_reservations.TryGetValue(corpseId, out var existing) && existing.BotId == botId)
            {
                _reservations[corpseId] = new Reservation(botId, now + ttl);
            }
        }
    }

    public bool IsReservedByOther(ushort corpseId, ushort botId, double now)
    {
        lock (_lock)
        {
            if (!_reservations.TryGetValue(corpseId, out var existing))
            {
                return false;
            }

            if (existing.ExpiresAt <= now)
            {
                _reservations.Remove(corpseId);
                return false;
            }

            return existing.BotId != botId;
        }
    }

    public void Release(ushort corpseId, ushort botId)
    {
        lock (_lock)
        {
            if (_reservations.TryGetValue(corpseId, out var existing) && existing.BotId == botId)
            {
                _reservations.Remove(corpseId);
            }
        }
    }

    public void ReleaseAllForBot(ushort botId)
    {
        lock (_lock)
        {
            var toRemove = new List<ushort>();
            foreach (var (corpseId, reservation) in _reservations)
            {
                if (reservation.BotId == botId)
                {
                    toRemove.Add(corpseId);
                }
            }

            for (int i = 0; i < toRemove.Count; i++)
            {
                _reservations.Remove(toRemove[i]);
            }
        }
    }

    public void PruneExpired(double now)
    {
        lock (_lock)
        {
            var toRemove = new List<ushort>();
            foreach (var (corpseId, reservation) in _reservations)
            {
                if (reservation.ExpiresAt <= now)
                {
                    toRemove.Add(corpseId);
                }
            }

            for (int i = 0; i < toRemove.Count; i++)
            {
                _reservations.Remove(toRemove[i]);
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _reservations.Clear();
        }
    }
}
