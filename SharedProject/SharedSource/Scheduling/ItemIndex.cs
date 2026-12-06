using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace ImprovedBots.Scheduling;

/// <summary>
/// Lightweight snapshot of a pickable item currently aboard a submarine.
/// Rebuilt on a fixed interval (e.g. 2 s) so multiple bots/features can query items without scanning <see cref="Item.ItemList"/> repeatedly.
/// </summary>
public static class ItemIndex
{
    public readonly record struct IndexedItem(
        Item Item,
        Submarine Submarine,
        Hull? Hull,
        Item? Container,
        Entity? RootOwner,
        Vector2 WorldPosition,
        int Quality,
        float ConditionPercentage);

    private static readonly object SyncRoot = new();
    private static readonly Dictionary<Identifier, List<IndexedItem>> ByPrefab = new();
    private static readonly Dictionary<Identifier, List<IndexedItem>> ByTag = new();
    private static HashSet<ushort> _previousIds = new();

    /// <summary>Monotonically incremented each time <see cref="Rebuild"/> completes.</summary>
    public static int Version { get; private set; }

    /// <summary>Unpaused game time (<see cref="Timing.TotalTimeUnpaused"/>) when <see cref="Rebuild"/> last completed.</summary>
    public static double LastRebuildTime { get; private set; }

    /// <summary>Prefab identifiers of items that appeared since the previous <see cref="Rebuild"/>.</summary>
    public static HashSet<Identifier> NewlyAppearedPrefabs { get; } = new();

    /// <summary>Tags of items that appeared since the previous <see cref="Rebuild"/>.</summary>
    public static HashSet<Identifier> NewlyAppearedTags { get; } = new();

    /// <summary>Rebuilds the index from <see cref="Item.ItemList"/>.</summary>
    public static void Rebuild()
    {
        lock (SyncRoot)
        {
            ByPrefab.Clear();
            ByTag.Clear();
            NewlyAppearedPrefabs.Clear();
            NewlyAppearedTags.Clear();

            var currentIds = new HashSet<ushort>();
            var items = Item.ItemList;

            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item == null || item.Removed || item.Submarine == null) { continue; }
                if (item.Prefab == null || item.Prefab.Identifier.IsEmpty) { continue; }

                // Skip structural/non-pickable fixtures from the general pickable item index.
                var pickable = item.GetComponent<Pickable>();
                if (pickable == null || !pickable.CanBePicked || pickable.IsAttached) { continue; }

                Entity? rootOwner = item.GetRootInventoryOwner();
                Vector2 worldPos = (rootOwner ?? item).WorldPosition;
                Hull? hull = (rootOwner as Item)?.CurrentHull ?? (rootOwner as Character)?.CurrentHull ?? item.CurrentHull;

                var indexed = new IndexedItem(
                    Item: item,
                    Submarine: item.Submarine,
                    Hull: hull,
                    Container: item.Container,
                    RootOwner: rootOwner,
                    WorldPosition: worldPos,
                    Quality: item.Quality,
                    ConditionPercentage: item.ConditionPercentage);

                AddToBucket(ByPrefab, item.Prefab.Identifier, indexed);

                bool isNew = currentIds.Add(item.ID) && _previousIds.Count > 0 && !_previousIds.Contains(item.ID);
                if (isNew)
                {
                    NewlyAppearedPrefabs.Add(item.Prefab.Identifier);
                }

                var itemTags = item.GetTags();
                foreach (var tag in itemTags)
                {
                    if (tag.IsEmpty) { continue; }
                    AddToBucket(ByTag, tag, indexed);
                    if (isNew)
                    {
                        NewlyAppearedTags.Add(tag);
                    }
                }
            }

            _previousIds = currentIds;
            Version++;
            LastRebuildTime = Timing.TotalTimeUnpaused;
        }
    }

    public static IReadOnlyList<IndexedItem> FindByPrefab(Identifier prefabId)
    {
        if (prefabId.IsEmpty) { return Array.Empty<IndexedItem>(); }
        lock (SyncRoot)
        {
            return ByPrefab.TryGetValue(prefabId, out var list)
                ? list.ToArray()
                : Array.Empty<IndexedItem>();
        }
    }

    public static IReadOnlyList<IndexedItem> FindByTag(Identifier tag)
    {
        if (tag.IsEmpty) { return Array.Empty<IndexedItem>(); }
        lock (SyncRoot)
        {
            return ByTag.TryGetValue(tag, out var list)
                ? list.ToArray()
                : Array.Empty<IndexedItem>();
        }
    }

    public static void Clear()
    {
        lock (SyncRoot)
        {
            ByPrefab.Clear();
            ByTag.Clear();
            _previousIds.Clear();
            NewlyAppearedPrefabs.Clear();
            NewlyAppearedTags.Clear();
            Version = 0;
            LastRebuildTime = 0.0;
        }
    }

    private static void AddToBucket(Dictionary<Identifier, List<IndexedItem>> map, Identifier key, IndexedItem entry)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = new List<IndexedItem>(4);
            map[key] = list;
        }
        list.Add(entry);
    }
}
