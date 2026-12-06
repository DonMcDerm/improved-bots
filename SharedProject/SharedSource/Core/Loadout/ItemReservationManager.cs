using System.Collections.Generic;

namespace ImprovedBots.Core.Loadout;

/// <summary>
/// First-come, first-served reservation table preventing multiple bots from targeting the same world item.
/// </summary>
public sealed class ItemReservationManager
{
    public const double DefaultTtlSeconds = 30.0;

    private readonly record struct Reservation(ushort BotId, double ExpiresAt);

    private readonly object _sync = new();
    private readonly Dictionary<ushort, Reservation> _byItem = new();

    public bool TryReserve(ushort itemId, ushort botId, double nowSeconds, double ttlSeconds = DefaultTtlSeconds)
    {
        lock (_sync)
        {
            PruneExpiredLocked(nowSeconds);
            if (_byItem.TryGetValue(itemId, out var existing) && existing.BotId != botId)
            {
                return false;
            }

            _byItem[itemId] = new Reservation(botId, nowSeconds + ttlSeconds);
            return true;
        }
    }

    public bool IsReservedByOther(ushort itemId, ushort botId, double nowSeconds)
    {
        lock (_sync)
        {
            PruneExpiredLocked(nowSeconds);
            return _byItem.TryGetValue(itemId, out var existing) && existing.BotId != botId;
        }
    }

    public void Release(ushort itemId, ushort botId)
    {
        lock (_sync)
        {
            if (_byItem.TryGetValue(itemId, out var existing) && existing.BotId == botId)
            {
                _byItem.Remove(itemId);
            }
        }
    }

    public void ReleaseAllForBot(ushort botId)
    {
        lock (_sync)
        {
            var toRemove = new List<ushort>();
            foreach (var kvp in _byItem)
            {
                if (kvp.Value.BotId == botId)
                {
                    toRemove.Add(kvp.Key);
                }
            }
            for (int i = 0; i < toRemove.Count; i++)
            {
                _byItem.Remove(toRemove[i]);
            }
        }
    }

    public void PruneExpired(double nowSeconds)
    {
        lock (_sync)
        {
            PruneExpiredLocked(nowSeconds);
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _byItem.Clear();
        }
    }

    private void PruneExpiredLocked(double nowSeconds)
    {
        if (_byItem.Count == 0) { return; }
        var expired = new List<ushort>();
        foreach (var kvp in _byItem)
        {
            if (kvp.Value.ExpiresAt <= nowSeconds)
            {
                expired.Add(kvp.Key);
            }
        }
        for (int i = 0; i < expired.Count; i++)
        {
            _byItem.Remove(expired[i]);
        }
    }
}
