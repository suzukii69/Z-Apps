using Microsoft.Data.Sqlite;
using SyncSamurai.Core.Models;

namespace SyncSamurai.Core.State;

/// <summary>
/// Per-job snapshot of every path as it was after the last successful sync, kept in SQLite.
/// It's what lets two-way sync tell "deleted here" from "new over there".
/// Updates are written per batch, so a crash mid-sync loses no finished work.
/// </summary>
public sealed class StateStore : IDisposable
{
    private readonly SqliteConnection _conn;

    public StateStore(string dbPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        _conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        _conn.Open();
        Exec("PRAGMA journal_mode=WAL;");
        Exec("""
            CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS files (
                path    TEXT PRIMARY KEY COLLATE NOCASE,
                is_dir  INTEGER NOT NULL,
                l_size  INTEGER NOT NULL,
                l_mtime INTEGER NOT NULL,
                r_size  INTEGER NOT NULL,
                r_mtime INTEGER NOT NULL);
            """);
    }

    /// <summary>
    /// If the job's folders changed since the state was recorded, the old state means nothing:
    /// clear it so the next run behaves like a first run (which never deletes).
    /// </summary>
    public bool EnsureRoots(string left, string right, string? leftNow = null, string? rightNow = null)
    {
        static string Key(string l, string r) => l.TrimEnd('\\').ToUpperInvariant() + "|" + r.TrimEnd('\\').ToUpperInvariant();
        string key = Key(left, right);
        string? stored = GetMeta("roots");
        if (stored == key) return false;
        // Recorded under where the folders are today (before portable paths, or just switched to one): same folders.
        if (stored == Key(leftNow ?? left, rightNow ?? right))
        {
            SetMeta("roots", key);
            return false;
        }
        bool hadState = stored != null;
        Exec("DELETE FROM files;");
        SetMeta("roots", key);
        return hadState;
    }

    public Dictionary<string, StateRecord> LoadAll()
    {
        var map = new Dictionary<string, StateRecord>(StringComparer.OrdinalIgnoreCase);
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT path, is_dir, l_size, l_mtime, r_size, r_mtime FROM files";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var rec = new StateRecord(r.GetString(0), r.GetInt64(1) != 0, r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5));
            map[rec.RelPath] = rec;
        }
        return map;
    }

    public void Apply(IReadOnlyCollection<StateRecord> upserts, IReadOnlyCollection<string> deletes)
    {
        if (upserts.Count == 0 && deletes.Count == 0) return;
        using var tx = _conn.BeginTransaction();

        using (var up = _conn.CreateCommand())
        {
            up.Transaction = tx;
            up.CommandText = """
                INSERT INTO files (path, is_dir, l_size, l_mtime, r_size, r_mtime) VALUES ($p, $d, $ls, $lm, $rs, $rm)
                ON CONFLICT(path) DO UPDATE SET path=$p, is_dir=$d, l_size=$ls, l_mtime=$lm, r_size=$rs, r_mtime=$rm
                """;
            var p = up.Parameters.Add("$p", SqliteType.Text);
            var d = up.Parameters.Add("$d", SqliteType.Integer);
            var ls = up.Parameters.Add("$ls", SqliteType.Integer);
            var lm = up.Parameters.Add("$lm", SqliteType.Integer);
            var rs = up.Parameters.Add("$rs", SqliteType.Integer);
            var rm = up.Parameters.Add("$rm", SqliteType.Integer);
            foreach (var u in upserts)
            {
                p.Value = u.RelPath; d.Value = u.IsDir ? 1 : 0;
                ls.Value = u.LSize; lm.Value = u.LMtime; rs.Value = u.RSize; rm.Value = u.RMtime;
                up.ExecuteNonQuery();
            }
        }

        using (var del = _conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM files WHERE path = $p";
            var p = del.Parameters.Add("$p", SqliteType.Text);
            foreach (var path in deletes)
            {
                p.Value = path;
                del.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    private string? GetMeta(string key)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    private void SetMeta(string key, string value)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT INTO meta (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = $v";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    private void Exec(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => _conn.Dispose();
}
