using Microsoft.Data.Sqlite;

namespace SnapClip.Core.Storage;

public sealed class SQLiteStore : IDisposable
{
    private readonly object _syncRoot = new();
    private readonly SqliteConnection _connection;

    public string DataDirectory { get; }
    public string ImagesDirectory { get; }
    public string DatabasePath { get; }

    public SQLiteStore(string? customDirectory = null)
    {
        DataDirectory = customDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SnapClip");
        ImagesDirectory = Path.Combine(DataDirectory, "Images");
        DatabasePath = Path.Combine(DataDirectory, "snapclip.sqlite");

        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(ImagesDirectory);

        _connection = new SqliteConnection($"Data Source={DatabasePath};Mode=ReadWriteCreate;Cache=Shared");
        _connection.Open();
        InitializeSchema();
    }

    public T Sync<T>(Func<SqliteConnection, T> action)
    {
        lock (_syncRoot)
        {
            return action(_connection);
        }
    }

    public void Sync(Action<SqliteConnection> action)
    {
        lock (_syncRoot)
        {
            action(_connection);
        }
    }

    private void InitializeSchema()
    {
        Sync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA foreign_keys = ON;

                CREATE TABLE IF NOT EXISTS clipboard_items (
                    id TEXT PRIMARY KEY,
                    kind TEXT NOT NULL,
                    text_content TEXT NOT NULL DEFAULT '',
                    image_filename TEXT,
                    file_paths_json TEXT,
                    source_app_name TEXT NOT NULL DEFAULT '',
                    source_process_name TEXT NOT NULL DEFAULT '',
                    content_hash TEXT NOT NULL,
                    is_pinned INTEGER NOT NULL DEFAULT 0,
                    byte_size INTEGER NOT NULL DEFAULT 0,
                    image_width INTEGER NOT NULL DEFAULT 0,
                    image_height INTEGER NOT NULL DEFAULT 0,
                    created_at REAL NOT NULL,
                    updated_at REAL NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_clip_updated ON clipboard_items(is_pinned DESC, updated_at DESC);
                CREATE INDEX IF NOT EXISTS idx_clip_hash ON clipboard_items(content_hash);

                CREATE TABLE IF NOT EXISTS phrase_groups (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    color_hex TEXT NOT NULL,
                    sort_order INTEGER NOT NULL DEFAULT 0,
                    created_at REAL NOT NULL
                );

                CREATE TABLE IF NOT EXISTS phrase_items (
                    id TEXT PRIMARY KEY,
                    group_id TEXT NOT NULL,
                    title TEXT NOT NULL DEFAULT '',
                    content TEXT NOT NULL,
                    sort_order INTEGER NOT NULL DEFAULT 0,
                    created_at REAL NOT NULL,
                    updated_at REAL NOT NULL,
                    shortcut_json TEXT,
                    FOREIGN KEY(group_id) REFERENCES phrase_groups(id) ON DELETE CASCADE
                );
                CREATE INDEX IF NOT EXISTS idx_phrase_group ON phrase_items(group_id, sort_order ASC);
                """;
            cmd.ExecuteNonQuery();

            // 幂等列迁移：旧库升级自动补齐 shortcut_json
            bool hasShortcut = false;
            using (var check = conn.CreateCommand())
            {
                check.CommandText = "PRAGMA table_info(phrase_items);";
                using var reader = check.ExecuteReader();
                while (reader.Read())
                {
                    if (string.Equals(reader.GetString(1), "shortcut_json", StringComparison.OrdinalIgnoreCase))
                    {
                        hasShortcut = true;
                        break;
                    }
                }
            }
            if (!hasShortcut)
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = "ALTER TABLE phrase_items ADD COLUMN shortcut_json TEXT;";
                alter.ExecuteNonQuery();
            }
        });
    }

    public void Dispose()
    {
        lock (_syncRoot)
        {
            _connection.Close();
            _connection.Dispose();
        }
    }
}
