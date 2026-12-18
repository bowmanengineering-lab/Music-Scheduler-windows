using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace MusicDirector.Core.Data;

[AttributeUsage(AttributeTargets.Property)]
public sealed class ColAttribute : Attribute
{
    public string Name { get; }
    public ColAttribute(string name) => Name = name;
}

/// <summary>The column holds JSON text (SQLAlchemy JSON type).</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class JsonColAttribute : Attribute { }

[AttributeUsage(AttributeTargets.Property)]
public sealed class NotMappedAttribute : Attribute { }

[AttributeUsage(AttributeTargets.Class)]
public sealed class TableAttribute : Attribute
{
    public string Name { get; }
    public TableAttribute(string name) => Name = name;
}

/// <summary>
/// Thin SQLite layer. Values are stored the way the web app's SQLAlchemy models store them
/// (DATETIME as "YYYY-MM-DD HH:MM:SS.ffffff", DATE as "YYYY-MM-DD", booleans as 0/1, JSON as
/// text), so the same database file works in both programs.
/// </summary>
public sealed class Db
{
    public string Path { get; }
    private readonly string _connectionString;
    private static readonly object WalLock = new();
    private bool _walChecked;

    public Db(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true,
            DefaultTimeout = 30,
            // Off on purpose, as in the web app: existing databases may hold orphans, and the
            // services guard deletes themselves
            ForeignKeys = false,
        }.ToString();
    }

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = false,
    };

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "PRAGMA busy_timeout=30000;";
            cmd.ExecuteNonQuery();
        }
        if (!_walChecked)
        {
            lock (WalLock)
            {
                if (!_walChecked)
                {
                    try
                    {
                        using var cmd = c.CreateCommand();
                        cmd.CommandText = "PRAGMA journal_mode=WAL;";
                        cmd.ExecuteScalar();
                    }
                    catch (SqliteException) { /* another process holds it; try again later */ }
                    _walChecked = true;
                }
            }
        }
        using (var cmd = c.CreateCommand())
        {
            // NORMAL is only safe under WAL; a rollback-journal database keeps FULL (as the web app does)
            cmd.CommandText = "PRAGMA journal_mode;";
            var mode = cmd.ExecuteScalar()?.ToString();
            cmd.CommandText = string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase) ? "PRAGMA synchronous=NORMAL;" : "PRAGMA synchronous=FULL;";
            cmd.ExecuteNonQuery();
        }
        return c;
    }

    // ── Value conversion (SQLAlchemy-compatible) ───────────────────────────────

    public static string FormatDateTime(DateTime dt) =>
        dt.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture);

    public static string FormatDate(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static DateTime? ParseDateTime(object? v)
    {
        if (v is null || v is DBNull) return null;
        if (v is DateTime dt) return dt;
        var s = v.ToString()!.Trim();
        if (s.Length == 0) return null;
        string[] formats =
        {
            "yyyy-MM-dd HH:mm:ss.ffffff", "yyyy-MM-dd HH:mm:ss.fff", "yyyy-MM-dd HH:mm:ss",
            "yyyy-MM-ddTHH:mm:ss.ffffff", "yyyy-MM-ddTHH:mm:ss.fff", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm",
            "yyyy-MM-dd HH:mm", "yyyy-MM-dd",
        };
        if (DateTime.TryParseExact(s, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var r))
            return r;
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out r)) return r;
        return null;
    }

    public static DateOnly? ParseDate(object? v)
    {
        if (v is null || v is DBNull) return null;
        var s = v.ToString()!.Trim();
        if (s.Length >= 10 && DateOnly.TryParseExact(s[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return d;
        return null;
    }

    public static object ToDbValue(object? value, PropertyInfo? prop = null)
    {
        if (value is null) return DBNull.Value;
        if (prop is not null && prop.GetCustomAttribute<JsonColAttribute>() is not null)
        {
            if (value is JsonNode node) return node.ToJsonString(JsonOptions);
            return JsonSerializer.Serialize(value, value.GetType(), JsonOptions);
        }
        return value switch
        {
            bool b => b ? 1 : 0,
            DateTime dt => FormatDateTime(dt),
            DateOnly d => FormatDate(d),
            Enum e => e.ToString(),
            _ => value,
        };
    }

    // ── Reflection mapping ─────────────────────────────────────────────────────

    public sealed record ColumnInfo(PropertyInfo Property, string Column, bool IsJson);

    private static readonly ConcurrentDictionary<Type, ColumnInfo[]> ColumnCache = new();
    private static readonly ConcurrentDictionary<Type, string> TableCache = new();

    public static ColumnInfo[] ColumnsOf(Type t) => ColumnCache.GetOrAdd(t, static type =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite && p.GetCustomAttribute<NotMappedAttribute>() is null)
            .Where(p => p.GetCustomAttribute<ColAttribute>() is not null)
            .Select(p => new ColumnInfo(p, p.GetCustomAttribute<ColAttribute>()!.Name, p.GetCustomAttribute<JsonColAttribute>() is not null))
            .ToArray());

    public static string TableOf<T>() => TableOf(typeof(T));

    public static string TableOf(Type t) => TableCache.GetOrAdd(t, static type =>
        type.GetCustomAttribute<TableAttribute>()?.Name ?? Schema.TableFor(type.Name));

    public static T MapRow<T>(IDataRecord r) where T : new()
    {
        var obj = new T();
        var cols = ColumnsOf(typeof(T));
        var names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < r.FieldCount; i++) names[r.GetName(i)] = i;
        foreach (var c in cols)
        {
            if (!names.TryGetValue(c.Column, out var idx)) continue;
            var raw = r.IsDBNull(idx) ? null : r.GetValue(idx);
            c.Property.SetValue(obj, Convert(raw, c.Property.PropertyType, c.IsJson));
        }
        return obj;
    }

    public static object? Convert(object? raw, Type target, bool isJson)
    {
        var nn = Nullable.GetUnderlyingType(target) ?? target;
        if (raw is null)
        {
            if (target.IsValueType && Nullable.GetUnderlyingType(target) is null) return Activator.CreateInstance(target);
            if (isJson && !target.IsValueType)
            {
                // A NULL JSON column: lists default to empty, nodes stay null
                if (target == typeof(JsonArray) || target == typeof(JsonObject) || target == typeof(JsonNode)) return null;
                if (target.IsGenericType && target.GetGenericTypeDefinition() == typeof(List<>))
                    return Activator.CreateInstance(target);
            }
            if (target == typeof(string)) return null;
            return null;
        }
        if (isJson)
        {
            var text = raw.ToString() ?? "";
            if (string.IsNullOrWhiteSpace(text) || text == "null")
            {
                if (target.IsGenericType && target.GetGenericTypeDefinition() == typeof(List<>)) return Activator.CreateInstance(target);
                return null;
            }
            try
            {
                if (target == typeof(JsonNode)) return JsonNode.Parse(text);
                if (target == typeof(JsonArray)) return JsonNode.Parse(text) as JsonArray;
                if (target == typeof(JsonObject)) return JsonNode.Parse(text) as JsonObject;
                return JsonSerializer.Deserialize(text, target, JsonOptions)
                       ?? (target.IsGenericType ? Activator.CreateInstance(target) : null);
            }
            catch (JsonException)
            {
                if (target.IsGenericType && target.GetGenericTypeDefinition() == typeof(List<>)) return Activator.CreateInstance(target);
                return null;
            }
        }
        if (nn == typeof(string)) return raw is string s ? s : raw.ToString();
        if (nn == typeof(int)) return raw switch { long l => (int)l, int i => i, double d => (int)d, string s => int.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var n) ? n : 0, _ => System.Convert.ToInt32(raw, CultureInfo.InvariantCulture) };
        if (nn == typeof(long)) return raw switch { long l => l, int i => (long)i, string s => long.TryParse(s, out var n) ? n : 0L, _ => System.Convert.ToInt64(raw, CultureInfo.InvariantCulture) };
        if (nn == typeof(double)) return raw switch { double d => d, long l => (double)l, string s => double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var n) ? n : 0.0, _ => System.Convert.ToDouble(raw, CultureInfo.InvariantCulture) };
        if (nn == typeof(bool)) return raw switch { long l => l != 0, int i => i != 0, bool b => b, string s => s is "1" or "True" or "true", _ => System.Convert.ToBoolean(raw, CultureInfo.InvariantCulture) };
        if (nn == typeof(DateTime)) return ParseDateTime(raw) ?? (target == typeof(DateTime) ? default(DateTime) : null);
        if (nn == typeof(DateOnly)) return ParseDate(raw) ?? (target == typeof(DateOnly) ? default(DateOnly) : null);
        return System.Convert.ChangeType(raw, nn, CultureInfo.InvariantCulture);
    }

    // ── Command helpers ────────────────────────────────────────────────────────

    public static SqliteCommand Cmd(SqliteConnection c, string sql, object? args = null, SqliteTransaction? tx = null)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        if (tx is not null) cmd.Transaction = tx;
        if (args is not null)
        {
            if (args is IDictionary<string, object?> dict)
            {
                foreach (var (k, v) in dict) cmd.Parameters.AddWithValue(k.StartsWith('@') ? k : "@" + k, ToDbValue(v));
            }
            else
            {
                foreach (var p in args.GetType().GetProperties())
                    cmd.Parameters.AddWithValue("@" + p.Name, ToDbValue(p.GetValue(args)));
            }
        }
        return cmd;
    }

    public static List<T> Query<T>(SqliteConnection c, string sql, object? args = null, SqliteTransaction? tx = null) where T : new()
    {
        using var cmd = Cmd(c, sql, args, tx);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(MapRow<T>(r));
        return list;
    }

    public static T? QueryOne<T>(SqliteConnection c, string sql, object? args = null, SqliteTransaction? tx = null) where T : class, new()
    {
        using var cmd = Cmd(c, sql, args, tx);
        using var r = cmd.ExecuteReader();
        return r.Read() ? MapRow<T>(r) : null;
    }

    public static List<object?[]> Rows(SqliteConnection c, string sql, object? args = null, SqliteTransaction? tx = null)
    {
        using var cmd = Cmd(c, sql, args, tx);
        using var r = cmd.ExecuteReader();
        var list = new List<object?[]>();
        while (r.Read())
        {
            var row = new object?[r.FieldCount];
            for (int i = 0; i < r.FieldCount; i++) row[i] = r.IsDBNull(i) ? null : r.GetValue(i);
            list.Add(row);
        }
        return list;
    }

    public static object? Scalar(SqliteConnection c, string sql, object? args = null, SqliteTransaction? tx = null)
    {
        using var cmd = Cmd(c, sql, args, tx);
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    public static long ScalarLong(SqliteConnection c, string sql, object? args = null, SqliteTransaction? tx = null)
    {
        var v = Scalar(c, sql, args, tx);
        return v is null ? 0 : System.Convert.ToInt64(v, CultureInfo.InvariantCulture);
    }

    public static int Execute(SqliteConnection c, string sql, object? args = null, SqliteTransaction? tx = null)
    {
        using var cmd = Cmd(c, sql, args, tx);
        return cmd.ExecuteNonQuery();
    }

    public static void Insert<T>(SqliteConnection c, T entity, SqliteTransaction? tx = null, bool orIgnore = false)
    {
        var cols = ColumnsOf(typeof(T));
        var table = TableOf<T>();
        var sb = new StringBuilder();
        sb.Append(orIgnore ? "INSERT OR IGNORE INTO " : "INSERT INTO ").Append(table).Append(" (");
        sb.Append(string.Join(", ", cols.Select(x => Quote(x.Column)))).Append(") VALUES (");
        sb.Append(string.Join(", ", cols.Select((_, i) => "@p" + i))).Append(')');
        using var cmd = c.CreateCommand();
        cmd.CommandText = sb.ToString();
        if (tx is not null) cmd.Transaction = tx;
        for (int i = 0; i < cols.Length; i++)
            cmd.Parameters.AddWithValue("@p" + i, ToDbValue(cols[i].Property.GetValue(entity), cols[i].Property));
        cmd.ExecuteNonQuery();
    }

    public static void Update<T>(SqliteConnection c, T entity, SqliteTransaction? tx = null)
    {
        var cols = ColumnsOf(typeof(T)).Where(x => x.Column != "id").ToArray();
        var table = TableOf<T>();
        var sb = new StringBuilder();
        sb.Append("UPDATE ").Append(table).Append(" SET ");
        sb.Append(string.Join(", ", cols.Select((x, i) => Quote(x.Column) + " = @p" + i)));
        sb.Append(" WHERE id = @id");
        using var cmd = c.CreateCommand();
        cmd.CommandText = sb.ToString();
        if (tx is not null) cmd.Transaction = tx;
        for (int i = 0; i < cols.Length; i++)
            cmd.Parameters.AddWithValue("@p" + i, ToDbValue(cols[i].Property.GetValue(entity), cols[i].Property));
        var idProp = ColumnsOf(typeof(T)).First(x => x.Column == "id").Property;
        cmd.Parameters.AddWithValue("@id", idProp.GetValue(entity)!);
        cmd.ExecuteNonQuery();
    }

    public static string Quote(string identifier) => identifier is "key" or "position" or "order" ? "\"" + identifier + "\"" : identifier;

    /// <summary>"@p0, @p1, ..." for an IN clause, adding the parameters to the command.</summary>
    public static string InList(SqliteCommand cmd, IEnumerable<string> values, string prefix = "in")
    {
        var names = new List<string>();
        int i = 0;
        foreach (var v in values)
        {
            var n = "@" + prefix + i++;
            cmd.Parameters.AddWithValue(n, v);
            names.Add(n);
        }
        return names.Count == 0 ? "NULL" : string.Join(", ", names);
    }

    public static List<T> QueryIn<T>(SqliteConnection c, string sqlWithIn, IEnumerable<string> ids, object? extra = null, SqliteTransaction? tx = null) where T : new()
    {
        var list = new List<T>();
        var idList = ids.Distinct().ToList();
        if (idList.Count == 0) return list;
        foreach (var chunk in idList.Chunk(500))
        {
            using var cmd = Cmd(c, "", extra, tx);
            var inl = InList(cmd, chunk);
            cmd.CommandText = sqlWithIn.Replace("{IN}", inl);
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(MapRow<T>(r));
        }
        return list;
    }
}
