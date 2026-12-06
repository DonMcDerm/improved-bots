using System;
using System.Collections.Generic;

namespace ImprovedBots.Core.Loadout;

/// <summary>
/// Resolved effective loadout produced by combining zero or more assigned loadouts for one bot.
/// </summary>
public sealed class EffectiveLoadout
{
    public static readonly EffectiveLoadout Empty = new(
        new Dictionary<LoadoutSlot, string>(),
        Array.Empty<LoadoutEntry>());

    public IReadOnlyDictionary<LoadoutSlot, string> Slots { get; }
    public IReadOnlyList<LoadoutEntry> Items { get; }
    public bool IsEmpty => Slots.Count == 0 && Items.Count == 0;

    public EffectiveLoadout(
        IReadOnlyDictionary<LoadoutSlot, string> slots,
        IReadOnlyList<LoadoutEntry> items)
    {
        Slots = slots;
        Items = items;
    }
}

/// <summary>
/// A resolved loadout requirement along with the names of the assigned loadout(s) that contributed it.
/// </summary>
public sealed record AttributedLoadoutItem(
    LoadoutSlot? Slot,
    string PrefabId,
    int Count,
    IReadOnlyList<string> SourceLoadoutNames);

/// <summary>
/// Resolves multiple ordered loadouts into a single <see cref="EffectiveLoadout"/>:
/// earliest-assigned wins conflicting wearable slots; general items are unioned with highest count winning.
/// </summary>
public static class LoadoutResolver
{
    public static EffectiveLoadout Resolve(IEnumerable<Loadout> assignedLoadoutsInOrder)
    {
        if (assignedLoadoutsInOrder == null) { return EffectiveLoadout.Empty; }

        var slots = new Dictionary<LoadoutSlot, string>();
        var items = new List<LoadoutEntry>();
        var itemIndexByPrefab = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var loadout in assignedLoadoutsInOrder)
        {
            if (loadout == null) { continue; }

            foreach (var kvp in loadout.Slots)
            {
                if (!string.IsNullOrWhiteSpace(kvp.Value) && !slots.ContainsKey(kvp.Key))
                {
                    string normalized = Loadout.NormalizePrefabId(kvp.Value);
                    if (!Loadout.IsForbiddenPrefabId(normalized))
                    {
                        slots[kvp.Key] = normalized;
                    }
                }
            }

            foreach (var entry in loadout.Items)
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.PrefabId)) { continue; }
                string normalized = Loadout.NormalizePrefabId(entry.PrefabId);
                if (Loadout.IsForbiddenPrefabId(normalized)) { continue; }

                if (itemIndexByPrefab.TryGetValue(normalized, out int existingIndex))
                {
                    var existing = items[existingIndex];
                    existing.Count = Math.Max(existing.Count, entry.Count);
                }
                else
                {
                    itemIndexByPrefab[normalized] = items.Count;
                    items.Add(new LoadoutEntry(normalized, entry.Count));
                }
            }
        }

        return slots.Count == 0 && items.Count == 0
            ? EffectiveLoadout.Empty
            : new EffectiveLoadout(slots, items);
    }

    /// <summary>
    /// Resolves assigned loadouts in fetch order (wearable slots in <see cref="LoadoutSlots.FetchOrder"/>,
    /// then general items), preserving which loadout name(s) each entry came from.
    /// </summary>
    public static IReadOnlyList<AttributedLoadoutItem> ResolveWithSources(IEnumerable<Loadout> assignedLoadoutsInOrder)
    {
        if (assignedLoadoutsInOrder == null) { return Array.Empty<AttributedLoadoutItem>(); }

        var winningSlots = new Dictionary<LoadoutSlot, (string PrefabId, string SourceName)>();
        var items = new List<(string PrefabId, int Count, List<string> Sources)>();
        var itemIndexByPrefab = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var loadout in assignedLoadoutsInOrder)
        {
            if (loadout == null) { continue; }
            string sourceName = string.IsNullOrWhiteSpace(loadout.Name) ? loadout.Id : loadout.Name;

            foreach (var kvp in loadout.Slots)
            {
                if (!string.IsNullOrWhiteSpace(kvp.Value) && !winningSlots.ContainsKey(kvp.Key))
                {
                    string normalized = Loadout.NormalizePrefabId(kvp.Value);
                    if (!Loadout.IsForbiddenPrefabId(normalized))
                    {
                        winningSlots[kvp.Key] = (normalized, sourceName);
                    }
                }
            }

            foreach (var entry in loadout.Items)
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.PrefabId)) { continue; }
                string normalized = Loadout.NormalizePrefabId(entry.PrefabId);
                if (Loadout.IsForbiddenPrefabId(normalized)) { continue; }

                if (itemIndexByPrefab.TryGetValue(normalized, out int existingIndex))
                {
                    var existing = items[existingIndex];
                    int count = Math.Max(existing.Count, entry.Count);
                    if (!existing.Sources.Contains(sourceName, StringComparer.OrdinalIgnoreCase))
                    {
                        existing.Sources.Add(sourceName);
                    }
                    items[existingIndex] = (normalized, count, existing.Sources);
                }
                else
                {
                    itemIndexByPrefab[normalized] = items.Count;
                    items.Add((normalized, Math.Max(1, entry.Count), new List<string> { sourceName }));
                }
            }
        }

        var result = new List<AttributedLoadoutItem>(winningSlots.Count + items.Count);
        for (int i = 0; i < LoadoutSlots.FetchOrder.Length; i++)
        {
            var slot = LoadoutSlots.FetchOrder[i];
            if (winningSlots.TryGetValue(slot, out var slotInfo))
            {
                result.Add(new AttributedLoadoutItem(slot, slotInfo.PrefabId, 1, new[] { slotInfo.SourceName }));
            }
        }

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            result.Add(new AttributedLoadoutItem(null, item.PrefabId, item.Count, item.Sources));
        }

        return result;
    }
}
