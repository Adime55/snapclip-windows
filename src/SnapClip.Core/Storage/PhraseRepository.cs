using System.Text.Json;
using Microsoft.Data.Sqlite;
using SnapClip.Core.Models;

namespace SnapClip.Core.Storage;

public sealed class PhraseRepository
{
    private readonly SQLiteStore _store;
    private List<PhraseGroup> _groups = new();
    private List<PhraseItem> _items = new();

    public IReadOnlyList<PhraseGroup> Groups => _groups;
    public IReadOnlyList<PhraseItem> Items => _items;

    public event Action? Changed;
    public event Action? ShortcutsChanged;

    public PhraseRepository(SQLiteStore store)
    {
        _store = store;
        Reload();
        EnsureDefaultGroupIfNeeded();
    }

    public void Reload()
    {
        _store.Sync(conn =>
        {
            var groups = new List<PhraseGroup>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT id, name, color_hex, sort_order, created_at FROM phrase_groups ORDER BY sort_order ASC, created_at ASC;";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    groups.Add(new PhraseGroup
                    {
                        Id = r.GetString(0),
                        Name = r.GetString(1),
                        ColorHex = r.GetString(2),
                        SortOrder = r.GetInt32(3),
                        CreatedAtUnix = r.GetDouble(4)
                    });
                }
            }

            var items = new List<PhraseItem>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT id, group_id, title, content, sort_order, created_at, updated_at, shortcut_json FROM phrase_items ORDER BY sort_order ASC, created_at ASC;";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    ShortcutSpec? sc = null;
                    if (!r.IsDBNull(7))
                    {
                        var json = r.GetString(7);
                        if (!string.IsNullOrWhiteSpace(json))
                        {
                            try { sc = JsonSerializer.Deserialize<ShortcutSpec>(json); } catch { }
                        }
                    }
                    items.Add(new PhraseItem
                    {
                        Id = r.GetString(0),
                        GroupId = r.GetString(1),
                        Title = r.GetString(2),
                        Content = r.GetString(3),
                        SortOrder = r.GetInt32(4),
                        CreatedAtUnix = r.GetDouble(5),
                        UpdatedAtUnix = r.GetDouble(6),
                        Shortcut = sc
                    });
                }
            }

            _groups = groups;
            _items = items;
        });
        Changed?.Invoke();
    }

    public void EnsureDefaultGroupIfNeeded()
    {
        if (_groups.Count == 0)
        {
            AddGroup("常用", PhraseGroup.PaletteHexes[0]);
        }
    }

    public string GroupName(string groupId) =>
        _groups.FirstOrDefault(g => g.Id == groupId)?.Name ?? string.Empty;

    public List<PhraseItem> FilteredItems(string? groupId, string query)
    {
        var q = query.Trim();
        if (!string.IsNullOrEmpty(q))
        {
            return _items
                .Where(i => i.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            i.Content.Contains(q, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        if (!string.IsNullOrEmpty(groupId))
        {
            return _items.Where(i => i.GroupId == groupId).ToList();
        }
        return _items.ToList();
    }

    public PhraseItem? PhraseUsingShortcut(ShortcutSpec spec, string? excludingId = null) =>
        _items.FirstOrDefault(i => i.Shortcut == spec && i.Id != excludingId);

    public PhraseGroup AddGroup(string name, string? colorHex = null)
    {
        var trimmed = name.Trim();
        if (string.IsNullOrEmpty(trimmed)) trimmed = "新分组";
        var hex = colorHex ?? PhraseGroup.PaletteHexes[_groups.Count % PhraseGroup.PaletteHexes.Length];
        var nextOrder = (_groups.Select(g => g.SortOrder).DefaultIfEmpty(-1).Max()) + 1;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var group = new PhraseGroup
        {
            Id = Guid.NewGuid().ToString("D"),
            Name = trimmed,
            ColorHex = hex,
            SortOrder = nextOrder,
            CreatedAtUnix = now
        };

        _store.Sync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO phrase_groups (id, name, color_hex, sort_order, created_at) VALUES ($id, $name, $hex, $order, $created);";
            cmd.Parameters.AddWithValue("$id", group.Id);
            cmd.Parameters.AddWithValue("$name", group.Name);
            cmd.Parameters.AddWithValue("$hex", group.ColorHex);
            cmd.Parameters.AddWithValue("$order", group.SortOrder);
            cmd.Parameters.AddWithValue("$created", group.CreatedAtUnix);
            cmd.ExecuteNonQuery();
        });

        Reload();
        return group;
    }

    public void UpdateGroup(string id, string name, string colorHex)
    {
        var trimmed = name.Trim();
        if (string.IsNullOrEmpty(trimmed)) return;
        _store.Sync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE phrase_groups SET name = $name, color_hex = $hex WHERE id = $id;";
            cmd.Parameters.AddWithValue("$name", trimmed);
            cmd.Parameters.AddWithValue("$hex", colorHex);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        });
        Reload();
    }

    public void DeleteGroup(string id)
    {
        if (_groups.Count <= 1) return;
        _store.Sync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM phrase_groups WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        });
        Reload();
        ShortcutsChanged?.Invoke();
    }

    public PhraseItem? AddPhrase(string groupId, string title, string content, ShortcutSpec? shortcut = null)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        var safeGroupId = ResolveValidGroupId(groupId);
        var trimmedTitle = title.Trim();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var nextOrder = (_items.Where(i => i.GroupId == safeGroupId).Select(i => i.SortOrder).DefaultIfEmpty(-1).Max()) + 1;
        var item = new PhraseItem
        {
            Id = Guid.NewGuid().ToString("D"),
            GroupId = safeGroupId,
            Title = trimmedTitle,
            Content = content,
            SortOrder = nextOrder,
            CreatedAtUnix = now,
            UpdatedAtUnix = now,
            Shortcut = shortcut
        };

        _store.Sync(conn =>
        {
            if (shortcut is not null)
                ClearDuplicateShortcutLocked(conn, shortcut, item.Id);

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO phrase_items (id, group_id, title, content, sort_order, created_at, updated_at, shortcut_json)
                VALUES ($id, $gid, $title, $content, $order, $created, $updated, $sc);
                """;
            cmd.Parameters.AddWithValue("$id", item.Id);
            cmd.Parameters.AddWithValue("$gid", item.GroupId);
            cmd.Parameters.AddWithValue("$title", item.Title);
            cmd.Parameters.AddWithValue("$content", item.Content);
            cmd.Parameters.AddWithValue("$order", item.SortOrder);
            cmd.Parameters.AddWithValue("$created", item.CreatedAtUnix);
            cmd.Parameters.AddWithValue("$updated", item.UpdatedAtUnix);
            cmd.Parameters.AddWithValue("$sc", EncodeShortcut(shortcut) ?? (object)DBNull.Value);
            cmd.ExecuteNonQuery();
        });

        Reload();
        if (shortcut is not null) ShortcutsChanged?.Invoke();
        return item;
    }

    public void UpdatePhrase(string id, string groupId, string title, string content, ShortcutSpec? shortcut = null)
    {
        if (string.IsNullOrWhiteSpace(content)) return;
        var safeGroupId = ResolveValidGroupId(groupId);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        _store.Sync(conn =>
        {
            if (shortcut is not null)
                ClearDuplicateShortcutLocked(conn, shortcut, id);

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE phrase_items
                SET group_id = $gid, title = $title, content = $content, updated_at = $updated, shortcut_json = $sc
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$gid", safeGroupId);
            cmd.Parameters.AddWithValue("$title", title.Trim());
            cmd.Parameters.AddWithValue("$content", content);
            cmd.Parameters.AddWithValue("$updated", now);
            cmd.Parameters.AddWithValue("$sc", EncodeShortcut(shortcut) ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        });

        Reload();
        ShortcutsChanged?.Invoke();
    }

    public void UpdatePhraseShortcut(string id, ShortcutSpec? shortcut)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _store.Sync(conn =>
        {
            if (shortcut is not null)
                ClearDuplicateShortcutLocked(conn, shortcut, id);

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE phrase_items SET shortcut_json = $sc, updated_at = $updated WHERE id = $id;";
            cmd.Parameters.AddWithValue("$sc", EncodeShortcut(shortcut) ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("$updated", now);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        });
        Reload();
        ShortcutsChanged?.Invoke();
    }

    public void DeletePhrase(string id)
    {
        _store.Sync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM phrase_items WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        });
        Reload();
        ShortcutsChanged?.Invoke();
    }

    public void MovePhrase(string id, int direction)
    {
        var target = _items.FirstOrDefault(i => i.Id == id);
        if (target is null) return;
        var siblings = _items.Where(i => i.GroupId == target.GroupId).ToList();
        var idx = siblings.FindIndex(i => i.Id == id);
        var nextIdx = idx + direction;
        if (idx < 0 || nextIdx < 0 || nextIdx >= siblings.Count) return;

        (siblings[idx], siblings[nextIdx]) = (siblings[nextIdx], siblings[idx]);
        PersistSortOrders(siblings);
    }

    public void ReorderPhrase(string draggedId, string targetId)
    {
        if (draggedId == targetId) return;
        var dragged = _items.FirstOrDefault(i => i.Id == draggedId);
        var target = _items.FirstOrDefault(i => i.Id == targetId);
        if (dragged is null || target is null || dragged.GroupId != target.GroupId) return;

        var siblings = _items.Where(i => i.GroupId == dragged.GroupId).ToList();
        var fromIdx = siblings.FindIndex(i => i.Id == draggedId);
        var toIdx = siblings.FindIndex(i => i.Id == targetId);
        if (fromIdx < 0 || toIdx < 0) return;

        var moved = siblings[fromIdx];
        siblings.RemoveAt(fromIdx);
        siblings.Insert(toIdx, moved);
        PersistSortOrders(siblings);
    }

    public string ExportBackupJson()
    {
        var payload = new PhraseBackupPayload
        {
            Version = 1,
            ExportedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Groups = _groups.ToList(),
            Items = _items.ToList()
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }

    public (int GroupsAdded, int PhrasesAdded) ImportBackupJson(string json)
    {
        var payload = JsonSerializer.Deserialize<PhraseBackupPayload>(json);
        if (payload is null) return (0, 0);

        int groupsAdded = 0;
        int phrasesAdded = 0;
        var groupIdMap = new Dictionary<string, string>();

        foreach (var g in payload.Groups)
        {
            var existing = _groups.FirstOrDefault(x => string.Equals(x.Name, g.Name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                groupIdMap[g.Id] = existing.Id;
            }
            else
            {
                var created = AddGroup(g.Name, string.IsNullOrWhiteSpace(g.ColorHex) ? null : g.ColorHex);
                groupIdMap[g.Id] = created.Id;
                groupsAdded++;
            }
        }

        EnsureDefaultGroupIfNeeded();
        var fallbackGroup = _groups[0].Id;

        foreach (var p in payload.Items)
        {
            if (string.IsNullOrWhiteSpace(p.Content)) continue;
            var targetGroupId = groupIdMap.TryGetValue(p.GroupId, out var mapped) ? mapped : fallbackGroup;
            bool exists = _items.Any(x => x.GroupId == targetGroupId && x.Content == p.Content);
            if (!exists)
            {
                var safeShortcut = p.Shortcut is not null && !ShortcutSpec.IsReservedSystemShortcut(p.Shortcut)
                    ? p.Shortcut
                    : null;
                if (AddPhrase(targetGroupId, p.Title, p.Content, safeShortcut) is not null)
                    phrasesAdded++;
            }
        }

        return (groupsAdded, phrasesAdded);
    }

    private void PersistSortOrders(List<PhraseItem> siblings)
    {
        _store.Sync(conn =>
        {
            using var tx = conn.BeginTransaction();
            for (int i = 0; i < siblings.Count; i++)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE phrase_items SET sort_order = $ord WHERE id = $id;";
                cmd.Parameters.AddWithValue("$ord", i);
                cmd.Parameters.AddWithValue("$id", siblings[i].Id);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        });
        Reload();
    }

    private string ResolveValidGroupId(string requestedGroupId)
    {
        if (_groups.Any(g => g.Id == requestedGroupId)) return requestedGroupId;
        EnsureDefaultGroupIfNeeded();
        return _groups[0].Id;
    }

    private static string? EncodeShortcut(ShortcutSpec? spec) =>
        spec is null ? null : JsonSerializer.Serialize(spec);

    private static void ClearDuplicateShortcutLocked(SqliteConnection conn, ShortcutSpec matching, string excludingId)
    {
        var idsToClear = new List<string>();
        using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT id, shortcut_json FROM phrase_items WHERE shortcut_json IS NOT NULL AND id != $ex;";
            q.Parameters.AddWithValue("$ex", excludingId);
            using var r = q.ExecuteReader();
            while (r.Read())
            {
                var rowId = r.GetString(0);
                var json = r.IsDBNull(1) ? null : r.GetString(1);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    try
                    {
                        var parsed = JsonSerializer.Deserialize<ShortcutSpec>(json);
                        if (parsed == matching) idsToClear.Add(rowId);
                    }
                    catch { }
                }
            }
        }
        foreach (var id in idsToClear)
        {
            using var u = conn.CreateCommand();
            u.CommandText = "UPDATE phrase_items SET shortcut_json = NULL WHERE id = $id;";
            u.Parameters.AddWithValue("$id", id);
            u.ExecuteNonQuery();
        }
    }
}
