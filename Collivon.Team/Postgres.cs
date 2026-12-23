using Microsoft.Data.Sqlite;
using Npgsql;

namespace Collivon.Collaboration;

internal static class Postgres
{
    const string Accounts = """
        CREATE TABLE IF NOT EXISTS users(name TEXT PRIMARY KEY COLLATE NOCASE, password TEXT, role TEXT, stamp INTEGER DEFAULT 1);
        CREATE TABLE IF NOT EXISTS profiles(login TEXT PRIMARY KEY COLLATE NOCASE, display TEXT NOT NULL UNIQUE COLLATE NOCASE);
        CREATE TABLE IF NOT EXISTS previous_names(display TEXT PRIMARY KEY COLLATE NOCASE, login TEXT NOT NULL COLLATE NOCASE);
        CREATE TABLE IF NOT EXISTS invites(hash TEXT PRIMARY KEY, role TEXT, expires INTEGER);
        CREATE TABLE IF NOT EXISTS audit(id INTEGER PRIMARY KEY, actor TEXT, action TEXT, detail TEXT, time TEXT);
        CREATE TABLE IF NOT EXISTS usage(actor TEXT PRIMARY KEY, runs INTEGER, tokens INTEGER, micros INTEGER);
        """;
    const string AgentTables = """
        CREATE TABLE IF NOT EXISTS job_limits(login TEXT PRIMARY KEY, parallelism INTEGER NOT NULL, seconds INTEGER NOT NULL, cpu_milli INTEGER NOT NULL DEFAULT 0, memory_mib INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS read_positions(principal TEXT,channel TEXT,last_id INTEGER NOT NULL,PRIMARY KEY(principal,channel));
        CREATE TABLE IF NOT EXISTS file_reviews(name TEXT PRIMARY KEY,rev INTEGER,job TEXT,trash INTEGER);
        CREATE TABLE IF NOT EXISTS agent_policy(id INTEGER PRIMARY KEY, data TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS room_prefs(principal TEXT,channel TEXT,muted INTEGER NOT NULL DEFAULT 0,pinned INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(principal,channel));
        CREATE TABLE IF NOT EXISTS archived_rooms(channel TEXT PRIMARY KEY);
        CREATE TABLE IF NOT EXISTS message_drafts(principal TEXT,channel TEXT,body TEXT NOT NULL,PRIMARY KEY(principal,channel));
        CREATE TABLE IF NOT EXISTS suggestions(id INTEGER PRIMARY KEY, data TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS agent_events(job TEXT, step INTEGER, message TEXT, PRIMARY KEY(job,step));
        """;
    const string Team = AgentTables + "\n" + """
        CREATE TABLE IF NOT EXISTS pages(name TEXT PRIMARY KEY, revision INTEGER, body TEXT);
        CREATE TABLE IF NOT EXISTS chat(id INTEGER PRIMARY KEY, data TEXT);
        CREATE TABLE IF NOT EXISTS audience(channel TEXT, principal TEXT, PRIMARY KEY(channel,principal));
        CREATE TABLE IF NOT EXISTS runs(id TEXT PRIMARY KEY, data TEXT, time TEXT);
        CREATE TABLE IF NOT EXISTS board(id INTEGER PRIMARY KEY, data TEXT, edits TEXT);
        CREATE TABLE IF NOT EXISTS last_run(id INTEGER PRIMARY KEY, data TEXT);
        CREATE TABLE IF NOT EXISTS spaces(id INTEGER PRIMARY KEY, channel TEXT UNIQUE NOT NULL);
        CREATE TABLE IF NOT EXISTS chat_agents(channel TEXT, agent TEXT, PRIMARY KEY(channel,agent));
        CREATE TABLE IF NOT EXISTS space_owners(channel TEXT PRIMARY KEY, principal TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS removed_spaces(id INTEGER PRIMARY KEY, channel TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS sandbox(id INTEGER PRIMARY KEY, enabled INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS identity(id INTEGER PRIMARY KEY, uid TEXT);
        CREATE TABLE IF NOT EXISTS versions(name TEXT, rev INTEGER, author TEXT, time TEXT, body TEXT, PRIMARY KEY(name,rev));
        """;

    static string connection = "";
    static string prefix = "";

    static string Schema(string file) => prefix + (file.StartsWith("space-", StringComparison.Ordinal)
        ? "r" + long.Parse(Path.GetFileNameWithoutExtension(file).Split('-')[2]) : Path.GetFileNameWithoutExtension(file));

    public static void Initialize(string home)
    {
        var config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CollivonDb", "postgres.conf");
        connection = Environment.GetEnvironmentVariable("COLLIVON_POSTGRES") ?? File.ReadAllText(config).Trim();
        Environment.SetEnvironmentVariable("COLLIVON_POSTGRES", null);
        var marker = Path.Combine(home, "postgres.id");
        var existing = File.Exists(marker);
        var id = existing ? Guid.ParseExact(File.ReadAllText(marker).Trim(), "N") : Guid.NewGuid();
        prefix = $"cv_{id:N}_";
        using var db = new NpgsqlConnection(connection);
        db.Open();
        if (existing)
        {
            using var check = new NpgsqlCommand($"SELECT 1 FROM {prefix}accounts.users LIMIT 1; SELECT uid FROM {prefix}team.identity", db);
            check.ExecuteNonQuery();
            return;
        }
        using var tx = db.BeginTransaction();
        Create(db, prefix + "accounts", Path.Combine(home, "accounts.db"), true);
        Create(db, prefix + "team", Path.Combine(home, "team.db"), false);
        foreach (var file in RoomFiles(db))
        {
            if (!File.Exists(Path.Combine(home, file))) throw new IOException($"기존 방 파일 누락 · {file}");
            Create(db, Schema(file), Path.Combine(home, file), false);
        }
        tx.Commit();
        File.WriteAllText(marker + ".tmp", id.ToString("N"));
        File.Move(marker + ".tmp", marker);
    }

    public static string[] RoomFiles(NpgsqlConnection db)
    {
        using var cmd = new NpgsqlCommand("SELECT uid,spaces.id FROM identity CROSS JOIN spaces", db);
        using var rows = cmd.ExecuteReader();
        List<string> files = [];
        while (rows.Read())
        {
            var uid = rows.GetString(0);
            if (!Guid.TryParseExact(uid, "N", out _)) throw new IOException("잘못된 방 식별자");
            files.Add($"space-{uid}-{rows.GetInt64(1)}.db");
        }
        return files.ToArray();
    }

    static void Create(NpgsqlConnection db, string schema, string? source, bool accounts)
    {
        var ddl = accounts ? Accounts : Team;
        var sql = ddl.Replace("INTEGER", "BIGINT")
            .Replace("COLLATE NOCASE", "COLLATE insensitive")
            .Replace("audit(id BIGINT", "audit(id BIGINT GENERATED BY DEFAULT AS IDENTITY")
            .Replace("chat(id BIGINT", "chat(id BIGINT GENERATED BY DEFAULT AS IDENTITY");
        foreach (var table in new[] { "runs", "audience", "chat_agents" })
            sql = sql.Replace(table + "(", table + "(rowid BIGINT GENERATED ALWAYS AS IDENTITY, ");
        using var cmd = new NpgsqlCommand($"CREATE SCHEMA {schema}; SET LOCAL search_path TO {schema}; " +
            (accounts ? "CREATE COLLATION insensitive (provider=icu,locale='und-u-ks-level2',deterministic=false);" : "") + sql, db);
        cmd.ExecuteNonQuery();
        if (File.Exists(source)) Transfer(db, source, ddl, true);
        var sequence = accounts ? "audit" : "chat";
        cmd.CommandText = $"SELECT setval(pg_get_serial_sequence('{sequence}','id'),coalesce(max(id),0)+1,false) FROM {sequence};" +
            (accounts ? "INSERT INTO profiles SELECT name,name FROM users WHERE NOT EXISTS (SELECT 1 FROM profiles WHERE login=name)" : """
            CREATE INDEX chat_channel ON chat ((data::json->>'Channel'),id);
            CREATE INDEX chat_message ON chat ((data::json->>'Id'));
            CREATE INDEX removed_channel ON removed_spaces(channel);
            INSERT INTO identity VALUES(1,upper(replace(gen_random_uuid()::text,'-',''))) ON CONFLICT DO NOTHING;
            INSERT INTO pages VALUES('notes.md',1,'') ON CONFLICT DO NOTHING;
            """);
        cmd.ExecuteNonQuery();
    }

    public static string RoomSchema(long? number) => prefix + (number == null ? "team" : "r" + number);

    // Rooms last opened by an older server may not have every table yet.
    public static HashSet<string> SchemasWith(NpgsqlConnection db, string table)
    {
        using var cmd = new NpgsqlCommand("SELECT schemaname FROM pg_tables WHERE tablename=@table AND starts_with(schemaname,@prefix)", db);
        cmd.Parameters.AddWithValue("table", table);
        cmd.Parameters.AddWithValue("prefix", prefix);
        using var rows = cmd.ExecuteReader();
        HashSet<string> names = [];
        while (rows.Read()) names.Add(rows.GetString(0));
        return names;
    }

    public static void CreateRoom(NpgsqlConnection db, long number)
    {
        Create(db, prefix + "r" + number, null, false);
        using var reset = new NpgsqlCommand($"SET LOCAL search_path TO {prefix}team", db);
        reset.ExecuteNonQuery();
    }

    public static NpgsqlConnection Open(string file)
    {
        var schema = Schema(file);
        var settings = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema, Pooling = false };
        // Notice a restarted database while idle, before the next user request needs it.
        if (settings.KeepAlive == 0) settings.KeepAlive = 10;
        var db = new NpgsqlConnection(settings.ConnectionString);
        try
        {
            db.Open();
            using var check = new NpgsqlCommand("SELECT current_schema()", db);
            if (check.ExecuteScalar() as string != schema)
                throw new IOException("PostgreSQL 작업 공간을 찾을 수 없습니다.");
            if(schema!=prefix+"accounts")
            {
                check.CommandText=AgentTables+"""
                    ALTER TABLE job_limits ADD COLUMN IF NOT EXISTS cpu_milli INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE job_limits ADD COLUMN IF NOT EXISTS memory_mib INTEGER NOT NULL DEFAULT 0;
                    CREATE INDEX IF NOT EXISTS chat_message ON chat ((data::json->>'Id'));
                    """;
                check.ExecuteNonQuery();
            }
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    static long retryAfter;
    static long outages;
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NpgsqlConnection, System.Runtime.CompilerServices.StrongBox<long>> verified = [];

    // Call only between units of work. Reopening inside a transaction would lose its earlier commands.
    public static bool Revive(NpgsqlConnection db)
    {
        var seen = verified.GetValue(db, _ => new(Interlocked.Read(ref outages)));
        var current = Interlocked.Read(ref outages);
        if (db.State == System.Data.ConnectionState.Open)
        {
            if (seen.Value == current) return true;
            // Another connection was lost. This one may be dead without knowing it yet.
            try
            {
                using var ping = new NpgsqlCommand("SELECT 1", db);
                ping.ExecuteScalar();
                seen.Value = current;
                return true;
            }
            catch (Exception e) when (e is NpgsqlException or InvalidOperationException) { }
        }
        else if (seen.Value == current) current = Interlocked.Increment(ref outages);
        if (Environment.TickCount64 < Volatile.Read(ref retryAfter)) return false;
        try
        {
            db.Close();
            db.Open();
            seen.Value = current;
            return true;
        }
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException or TimeoutException)
        {
            Volatile.Write(ref retryAfter, Environment.TickCount64 + 2000);
            return false;
        }
    }

    public static bool Lost(Exception e, NpgsqlConnection db) => e switch
    {
        PostgresException p => p.SqlState is "57P01" or "57P02" or "57P03",
        NpgsqlException => true,
        InvalidOperationException => db.State != System.Data.ConnectionState.Open,
        _ => false
    };

    public static Microsoft.AspNetCore.SignalR.HubException Unavailable()
    {
        Interlocked.Increment(ref outages);
        return new("데이터베이스 연결이 끊겼습니다. 자동으로 다시 연결합니다. 잠시 후 다시 시도하세요.") { Data = { ["database"] = true } };
    }
    public static bool Outage(Exception e) => e.Data.Contains("database");

    public static void DropRoom(NpgsqlConnection db, NpgsqlConnection room)
    {
        using var read = new NpgsqlCommand("SELECT current_schema()", room);
        var schema = (string)read.ExecuteScalar()!;
        if (!schema.StartsWith(prefix + "r") || !long.TryParse(schema[(prefix.Length+1)..], out _)) throw new InvalidOperationException();
        using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", db);
        drop.ExecuteNonQuery();
    }

    public static void Export(NpgsqlConnection db, string path, bool accounts) =>
        Transfer(db, path, accounts ? Accounts : Team, false);

    // Only use table and column names from our own DDL, never from an imported file.
    static void Transfer(NpgsqlConnection db, string path, string ddl, bool import)
    {
        using var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = path, Pooling = false, Mode = import ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate }.ToString());
        sqlite.Open();
        using var tx = sqlite.BeginTransaction(deferred: true);
        using var setup = sqlite.CreateCommand();
        setup.Transaction = tx;
        setup.CommandText = import ? "PRAGMA quick_check" : ddl;
        if (import)
        {
            if (setup.ExecuteScalar() as string != "ok") throw new IOException("SQLite 무결성 오류");
        }
        else setup.ExecuteNonQuery();
        foreach (var line in ddl.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var table = line.Split('(')[0].Split(' ')[^1];
            setup.CommandText = $"SELECT name FROM pragma_table_info('{table}')";
            var columns = new List<string>();
            using (var names = setup.ExecuteReader())
                while (names.Read()) columns.Add(names.GetString(0));
            if (columns.Count == 0)
            {
                if (table is "users" or "pages") throw new IOException("SQLite 필수 테이블 누락");
                continue;
            }
            using var metadata = new NpgsqlCommand($"SELECT * FROM {table} LIMIT 0", db);
            using (var names = metadata.ExecuteReader())
                columns = Enumerable.Range(0,names.FieldCount).Select(names.GetName).Where(n => n != "rowid" && columns.Contains(n)).ToList();
            var fields = string.Join(",", columns);
            var order = import || table is "runs" or "audience" or "chat_agents" ? " ORDER BY rowid" : "";
            using System.Data.Common.DbCommand read = import ? sqlite.CreateCommand() : db.CreateCommand();
            using System.Data.Common.DbCommand write = import ? db.CreateCommand() : sqlite.CreateCommand();
            (import ? read : write).Transaction = tx;
            read.CommandText = $"SELECT {fields} FROM {table}{order}";
            write.CommandText = $"INSERT INTO {table}({fields}) VALUES({string.Join(",", columns.Select(n => "@p_"+n))})";
            foreach (var column in columns)
            {
                var parameter = write.CreateParameter();
                parameter.ParameterName = "@p_" + column;
                write.Parameters.Add(parameter);
            }
            using var rows = read.ExecuteReader();
            while (rows.Read())
            {
                for (int i=0;i<columns.Count;i++) write.Parameters[i].Value = rows.GetValue(i);
                if (write.ExecuteNonQuery() != 1) throw new IOException("데이터 전송 실패");
            }
        }
        tx.Commit();
    }
}
