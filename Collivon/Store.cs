using Microsoft.Data.Sqlite;

namespace Collivon;

internal sealed class Store : IDisposable
{
    private readonly SqliteConnection db;

    public Store(string file)
    {
        db = new(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
        db.Open();
        using var init = Command("""
            CREATE TABLE IF NOT EXISTS projects(folder TEXT PRIMARY KEY COLLATE NOCASE, touched INTEGER);
            CREATE TABLE IF NOT EXISTS sessions(id INTEGER PRIMARY KEY, folder TEXT COLLATE NOCASE,
                title TEXT, agent TEXT, edit INTEGER, thread TEXT, touched INTEGER);
            CREATE TABLE IF NOT EXISTS entries(id INTEGER PRIMARY KEY, session INTEGER,
                kind TEXT, sender TEXT, body TEXT, time TEXT);
            CREATE INDEX IF NOT EXISTS by_session ON entries(session, id);
            CREATE TABLE IF NOT EXISTS preferences(name TEXT PRIMARY KEY, value INTEGER);
            CREATE TABLE IF NOT EXISTS team_git(space TEXT, login TEXT, folder TEXT NOT NULL, PRIMARY KEY(space,login));
            CREATE TABLE IF NOT EXISTS team_view(id INTEGER PRIMARY KEY, room TEXT, endpoint TEXT, nickname TEXT, channel TEXT, document TEXT);
            """);
        init.ExecuteNonQuery();
        using var version = Command("PRAGMA user_version");
        if ((long)version.ExecuteScalar()! == 0)
        {
            using var upgrade = Command("""
                BEGIN IMMEDIATE;
                ALTER TABLE sessions ADD COLUMN model TEXT NOT NULL DEFAULT '';
                ALTER TABLE sessions ADD COLUMN effort TEXT NOT NULL DEFAULT '';
                ALTER TABLE sessions ADD COLUMN pinned INTEGER NOT NULL DEFAULT 0;
                PRAGMA user_version=1;
                COMMIT;
                """);
            upgrade.ExecuteNonQuery();
        }
    }

    private SqliteCommand Command(string sql, params object?[] values)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        for (var i = 0; i < values.Length; i++)
            cmd.Parameters.AddWithValue($"@p{i}", values[i] ?? DBNull.Value);
        return cmd;
    }

    internal string? Repository(string space,string login)
    {
        using var cmd=Command("SELECT folder FROM team_git WHERE space=@p0 AND login=@p1",space,login);
        return cmd.ExecuteScalar() as string;
    }

    internal void LinkRepository(string space,string login,string? folder)
    {
        using var cmd=folder==null ? Command("DELETE FROM team_git WHERE space=@p0 AND login=@p1",space,login) :
            Command("INSERT OR REPLACE INTO team_git VALUES(@p0,@p1,@p2)",space,login,folder);
        cmd.ExecuteNonQuery();
    }

    // Older versions kept only light or dark.
    public string Theme
    {
        get
        {
            using var cmd = Command("SELECT value FROM preferences WHERE name='theme'");
            return cmd.ExecuteScalar() is long i && i >= 0 && i < Themes.All.Length ? Themes.All[i].Key : Option("dark") ? "Dark" : "Work";
        }
        set
        {
            using var cmd = Command("INSERT OR REPLACE INTO preferences VALUES('theme', @p0)", Array.FindIndex(Themes.All, t => t.Key == value));
            cmd.ExecuteNonQuery();
        }
    }
    internal record TeamView(string Room, string Endpoint, string Nickname, string Channel, string Document);
    public TeamView? LastTeam
    {
        get
        {
            using var cmd = Command("SELECT room,endpoint,nickname,channel,document FROM team_view WHERE id=1");
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? new(reader.GetString(0),reader.GetString(1),reader.GetString(2),reader.GetString(3),reader.GetString(4)) : null;
        }
        set
        {
            using var cmd = value == null ? Command("DELETE FROM team_view") :
                Command("INSERT OR REPLACE INTO team_view VALUES(1,@p0,@p1,@p2,@p3,@p4)",value.Room,value.Endpoint,value.Nickname,value.Channel,value.Document);
            cmd.ExecuteNonQuery();
        }
    }
    public bool Notifications { get => Option("notifications"); set => SetOption("notifications", value); }

    private bool Option(string key)
    {
        using var cmd = Command("SELECT value FROM preferences WHERE name=@p0", key);
        return cmd.ExecuteScalar() is 1L;
    }

    private void SetOption(string key, bool value)
    {
        using var cmd = Command("INSERT OR REPLACE INTO preferences VALUES(@p0, @p1)", key, value);
        cmd.ExecuteNonQuery();
    }

    public List<Project> Projects()
    {
        using var cmd = Command("SELECT folder FROM projects ORDER BY touched DESC");
        using var rows = cmd.ExecuteReader();
        var list = new List<Project>();
        while (rows.Read()) list.Add(new Project(rows.GetString(0)));
        return list;
    }

    public void Touch(Project project)
    {
        using var cmd = Command("INSERT OR REPLACE INTO projects VALUES (@p0,@p1)", project.Folder, DateTime.UtcNow.Ticks);
        cmd.ExecuteNonQuery();
    }

    public IEnumerable<Session> Sessions(Project project)
    {
        using var cmd = Command("""
            SELECT id,title,agent,edit,thread,model,effort,pinned,
                (SELECT kind FROM entries WHERE session=sessions.id ORDER BY id DESC LIMIT 1),touched
            FROM sessions WHERE folder=@p0 ORDER BY pinned DESC,touched DESC
            """, project.Folder);
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
            yield return new Session(project)
            {
                Id = rows.GetInt64(0), Title = rows.GetString(1), Agent = rows.GetString(2),
                Edit = rows.GetBoolean(3), Thread = rows.IsDBNull(4) ? null : rows.GetString(4),
                Model = rows.GetString(5), Effort = rows.GetString(6), Pinned = rows.GetBoolean(7),
                Touched = rows.IsDBNull(9) ? 0 : rows.GetInt64(9), Configurable = false, Status = Session.LastStatus(rows.GetString(8))
            };
    }

    public void Load(Session s)
    {
        if (s.Id == 0 || s.Entries.Count > 0) return;
        using var cmd = Command("SELECT kind,sender,body,time FROM entries WHERE session=@p0 ORDER BY id", s.Id);
        using var rows = cmd.ExecuteReader();
        while (rows.Read()) s.Entries.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3)));
    }

    public void Append(Session s, string kind, string sender, string body)
    {
        var now = DateTime.Now;
        var entry = new Entry(kind, sender, body, now.ToString("MM.dd  HH:mm"));
        using var tx = db.BeginTransaction();
        var id = s.Id;
        if (id == 0)
        {
            using var insert = Command("""
                INSERT INTO sessions(folder,title,agent,edit,model,effort) VALUES (@p0,@p1,@p2,@p3,@p4,@p5);
                SELECT last_insert_rowid();
                """, s.Project.Folder, s.Title, s.Agent, s.Edit, s.Model, s.Effort);
            insert.Transaction = tx;
            id = (long)insert.ExecuteScalar()!;
        }
        using var add = Command("""
            UPDATE sessions SET thread=@p1, touched=@p2 WHERE id=@p0;
            INSERT INTO entries(session,kind,sender,body,time) VALUES (@p0,@p3,@p4,@p5,@p6);
            """, id, s.Thread, DateTime.UtcNow.Ticks, kind, sender, body, entry.Time);
        add.Transaction = tx;
        add.ExecuteNonQuery();
        tx.Commit();
        s.Touched = now.ToUniversalTime().Ticks;
        s.Id = id;
        s.Configurable = false;
        s.Entries.Add(entry);
    }

    public void Update(Session s, string title, bool pinned)
    {
        using var cmd = Command("UPDATE sessions SET title=@p1,pinned=@p2 WHERE id=@p0", s.Id, title, pinned);
        cmd.ExecuteNonQuery();
        s.Title = title;
        s.Pinned = pinned;
    }

    public void Delete(Session s)
    {
        using var tx = db.BeginTransaction();
        using var cmd = Command("DELETE FROM entries WHERE session=@p0; DELETE FROM sessions WHERE id=@p0", s.Id);
        cmd.Transaction = tx;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public void Dispose() => db.Dispose();
}
