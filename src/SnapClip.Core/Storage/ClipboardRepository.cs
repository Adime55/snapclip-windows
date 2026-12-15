using System.Text.Json;
using Microsoft.Data.Sqlite;
using SnapClip.Core.Models;

namespace SnapClip.Core.Storage;

public sealed class ClipboardRepository
{
    private readonly SQLiteStore _store;
    private List<ClipboardItem> _items = new();

    public IReadOnlyList<ClipboardItem> Items => _items;
    public string ImagesDirectory => _store.ImagesDirectory;

    public event Action? Changed;

    public ClipboardRepository(SQLiteStore store)
    {
        _store = store;
        Reload();
    }

    public void Reload()
    {
        _store.Sync(conn =>
        {
            var list = new List<ClipboardItem>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, kind, text_content, image_filename, file_paths_json,
                       source_app_name, source_process_name, content_hash,
                       is_pinned, byte_size, image_width, image_height, created_at, updated_at
                FROM clipboard_items
                ORDER BY is_pinned DESC, updated_at DESC;
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var kindStr = r.GetString(1);
                var kind = Enum.TryParse<ClipboardItemKind>(kindStr, true, out var parsed)
                    ? parsed
                    : ClipboardItemKind.Text;

                var files = new List<string>();
                if (!r.IsDBNull(4))
                {
                    try { files = JsonSerializer.Deserialize<List<string>>(r.GetString(4)) ?? new(); } catch { }
                }

                list.Add(new ClipboardItem
                {
                    Id = r.GetString(0),
                    Kind = kind,
                    TextContent = r.GetString(2),
                    ImageFileName = r.IsDBNull(3) ? null : r.GetString(3),
                    FilePaths = files,
                    SourceAppName = r.GetString(5),
                    SourceProcessName = r.GetString(6),
                    ContentHash = r.GetString(7),
                    IsPinned = r.GetInt32(8) != 0,
                    ByteSize = r.GetInt32(9),
                    ImageWidth = r.GetInt32(10),
                    ImageHeight = r.GetInt32(11),
                    CreatedAt = DateTimeOffset.FromUnixTimeSeconds((long)r.GetDouble(12)),
                    UpdatedAt = DateTimeOffset.FromUnixTimeSeconds((long)r.GetDouble(13))
                });
            }
            _items = list;
        });
        Changed?.Invoke();
    }

    public string? FullImagePath(ClipboardItem item) =>
        string.IsNullOrWhiteSpace(item.ImageFileName) ? null : Path.Combine(_store.ImagesDirectory, item.ImageFileName);

    public List<ClipboardItem> FilteredItems(ClipboardFilter filter, string query)
    {
        IEnumerable<ClipboardItem> seq = _items;
        seq = filter switch
        {
            ClipboardFilter.Text => seq.Where(i => i.Kind == ClipboardItemKind.Text),
            ClipboardFilter.Image => seq.Where(i => i.Kind == ClipboardItemKind.Image),
            ClipboardFilter.Link => seq.Where(i => i.Kind == ClipboardItemKind.Link),
            ClipboardFilter.File => seq.Where(i => i.Kind == ClipboardItemKind.File),
            ClipboardFilter.Pinned => seq.Where(i => i.IsPinned),
            _ => seq
        };

        var q = query.Trim();
        if (!string.IsNullOrEmpty(q))
        {
            seq = seq.Where(i =>
                i.TextContent.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                i.SourceAppName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                i.FilePaths.Any(p => p.Contains(q, StringComparison.OrdinalIgnoreCase)));
        }

        return seq.ToList();
    }

    public void UpsertText(string text, ClipboardItemKind kind, string sourceApp, string sourceProc, int historyLimit)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var hash = ClipboardClassifier.Sha256Hex($"{kind}:{text}");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var bytes = System.Text.Encoding.UTF8.GetByteCount(text);

        UpsertCore(
            hash: hash,
            kind: kind,
            textContent: text,
            imageFileName: null,
            filePaths: null,
            sourceApp: sourceApp,
            sourceProc: sourceProc,
            byteSize: bytes,
            imageWidth: 0,
            imageHeight: 0,
            nowUnix: now,
            historyLimit: historyLimit);
    }

    public void UpsertImage(byte[] pngBytes, int width, int height, string sourceApp, string sourceProc, int historyLimit)
    {
        if (pngBytes.Length == 0) return;
        var hash = ClipboardClassifier.Sha256Hex(pngBytes);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var existing = _items.FirstOrDefault(i => i.ContentHash == hash && i.Kind == ClipboardItemKind.Image);
        string fileName = existing?.ImageFileName ?? $"{hash[..24]}.png";
        var fullPath = Path.Combine(_store.ImagesDirectory, fileName);
        if (!File.Exists(fullPath))
        {
            File.WriteAllBytes(fullPath, pngBytes);
        }

        UpsertCore(
            hash: hash,
            kind: ClipboardItemKind.Image,
            textContent: string.Empty,
            imageFileName: fileName,
            filePaths: null,
            sourceApp: sourceApp,
            sourceProc: sourceProc,
            byteSize: pngBytes.Length,
            imageWidth: width,
            imageHeight: height,
            nowUnix: now,
            historyLimit: historyLimit);
    }

    public void UpsertFiles(List<string> paths, string sourceApp, string sourceProc, int historyLimit)
    {
        if (paths.Count == 0) return;
        var joined = string.Join("\n", paths);
        var hash = ClipboardClassifier.Sha256Hex($"File:{joined}");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        UpsertCore(
            hash: hash,
            kind: ClipboardItemKind.File,
            textContent: joined,
            imageFileName: null,
            filePaths: paths,
            sourceApp: sourceApp,
            sourceProc: sourceProc,
            byteSize: System.Text.Encoding.UTF8.GetByteCount(joined),
            imageWidth: 0,
            imageHeight: 0,
            nowUnix: now,
            historyLimit: historyLimit);
    }

    public void TogglePin(string id)
    {
        _store.Sync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE clipboard_items SET is_pinned = CASE WHEN is_pinned = 0 THEN 1 ELSE 0 END WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        });
        Reload();
    }

    public void DeleteItem(string id)
    {
        string? orphanImage = _items.FirstOrDefault(i => i.Id == id)?.ImageFileName;
        _store.Sync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM clipboard_items WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        });
        Reload();
        TryDeleteOrphanImage(orphanImage);
    }

    public void ClearUnpinnedHistory()
    {
        var removedImages = _items.Where(i => !i.IsPinned && !string.IsNullOrEmpty(i.ImageFileName))
            .Select(i => i.ImageFileName!)
            .ToList();
        _store.Sync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM clipboard_items WHERE is_pinned = 0;";
            cmd.ExecuteNonQuery();
        });
        Reload();
        foreach (var img in removedImages) TryDeleteOrphanImage(img);
    }

    public (int Count, long TotalBytes) ImageCacheStats()
    {
        if (!Directory.Exists(_store.ImagesDirectory)) return (0, 0);
        var files = Directory.GetFiles(_store.ImagesDirectory);
        long total = 0;
        foreach (var f in files)
        {
            try { total += new FileInfo(f).Length; } catch { }
        }
        return (files.Length, total);
    }

    public void CleanOrphanImages()
    {
        if (!Directory.Exists(_store.ImagesDirectory)) return;
        var referenced = _items.Where(i => !string.IsNullOrEmpty(i.ImageFileName))
            .Select(i => i.ImageFileName!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.GetFiles(_store.ImagesDirectory))
        {
            if (!referenced.Contains(Path.GetFileName(file)))
            {
                try { File.Delete(file); } catch { }
            }
        }
    }

    private void UpsertCore(
        string hash,
        ClipboardItemKind kind,
        string textContent,
        string? imageFileName,
        List<string>? filePaths,
        string sourceApp,
        string sourceProc,
        int byteSize,
        int imageWidth,
        int imageHeight,
        double nowUnix,
        int historyLimit)
    {
        List<string> prunedImages = new();

        _store.Sync(conn =>
        {
            string? existingId = null;
            using (var q = conn.CreateCommand())
            {
                q.CommandText = "SELECT id FROM clipboard_items WHERE content_hash = $h LIMIT 1;";
                q.Parameters.AddWithValue("$h", hash);
                existingId = q.ExecuteScalar() as string;
            }

            if (existingId is not null)
            {
                using var u = conn.CreateCommand();
                u.CommandText = "UPDATE clipboard_items SET updated_at = $now, source_app_name = $app, source_process_name = $proc WHERE id = $id;";
                u.Parameters.AddWithValue("$now", nowUnix);
                u.Parameters.AddWithValue("$app", sourceApp);
                u.Parameters.AddWithValue("$proc", sourceProc);
                u.Parameters.AddWithValue("$id", existingId);
                u.ExecuteNonQuery();
            }
            else
            {
                using var ins = conn.CreateCommand();
                ins.CommandText = """
                    INSERT INTO clipboard_items (
                        id, kind, text_content, image_filename, file_paths_json,
                        source_app_name, source_process_name, content_hash,
                        is_pinned, byte_size, image_width, image_height, created_at, updated_at
                    ) VALUES (
                        $id, $kind, $text, $img, $files,
                        $app, $proc, $hash,
                        0, $bytes, $w, $h, $now, $now
                    );
                    """;
                ins.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
                ins.Parameters.AddWithValue("$kind", kind.ToString());
                ins.Parameters.AddWithValue("$text", textContent);
                ins.Parameters.AddWithValue("$img", imageFileName ?? (object)DBNull.Value);
                ins.Parameters.AddWithValue("$files", filePaths is null ? (object)DBNull.Value : JsonSerializer.Serialize(filePaths));
                ins.Parameters.AddWithValue("$app", sourceApp);
                ins.Parameters.AddWithValue("$proc", sourceProc);
                ins.Parameters.AddWithValue("$hash", hash);
                ins.Parameters.AddWithValue("$bytes", byteSize);
                ins.Parameters.AddWithValue("$w", imageWidth);
                ins.Parameters.AddWithValue("$h", imageHeight);
                ins.Parameters.AddWithValue("$now", nowUnix);
                ins.ExecuteNonQuery();
            }

            int safeLimit = Math.Max(20, historyLimit);
            using (var selOld = conn.CreateCommand())
            {
                selOld.CommandText = """
                    SELECT id, image_filename FROM clipboard_items
                    WHERE is_pinned = 0
                    ORDER BY updated_at DESC
                    LIMIT -1 OFFSET $limit;
                    """;
                selOld.Parameters.AddWithValue("$limit", safeLimit);
                var oldIds = new List<string>();
                using var r = selOld.ExecuteReader();
                while (r.Read())
                {
                    oldIds.Add(r.GetString(0));
                    if (!r.IsDBNull(1)) prunedImages.Add(r.GetString(1));
                }
                foreach (var oid in oldIds)
                {
                    using var del = conn.CreateCommand();
                    del.CommandText = "DELETE FROM clipboard_items WHERE id = $id;";
                    del.Parameters.AddWithValue("$id", oid);
                    del.ExecuteNonQuery();
                }
            }
        });

        Reload();
        foreach (var img in prunedImages) TryDeleteOrphanImage(img);
    }

    private void TryDeleteOrphanImage(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return;
        bool stillUsed = _items.Any(i => string.Equals(i.ImageFileName, fileName, StringComparison.OrdinalIgnoreCase));
        if (!stillUsed)
        {
            var full = Path.Combine(_store.ImagesDirectory, fileName);
            try { if (File.Exists(full)) File.Delete(full); } catch { }
        }
    }
}
