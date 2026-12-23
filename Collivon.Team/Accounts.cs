using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Npgsql;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Collivon.Collaboration;

internal sealed class Accounts : IDisposable
{
    private readonly NpgsqlConnection db;
    private readonly PasswordHasher<string> hasher = new();
    private readonly object sync = new();
    private readonly byte[] bootstrap;
    private readonly SymmetricSecurityKey signing = new(RandomNumberGenerator.GetBytes(32));
    public readonly bool Local;
    readonly decimal? budget;
    public readonly string Workspace = Environment.GetEnvironmentVariable("COLLIVON_WORKSPACE") ?? "Collivon";
    private const string Issuer = "Collivon.Team";

    readonly int minimumPasswordLength;

    public Accounts(bool local, string key, bool embedded)
    {
        Local = local;
        minimumPasswordLength = embedded ? Credentials.LocalMinimum : Credentials.ServerMinimum;
        if (Environment.GetEnvironmentVariable("COLLIVON_AGENT_BUDGET_USD") is { Length: > 0 } raw)
        {
            if (!decimal.TryParse(raw, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var usd) || usd < 0)
                throw new InvalidOperationException("COLLIVON_AGENT_BUDGET_USD 값을 확인하세요.");
            budget = usd;
        }
        bootstrap = Encoding.ASCII.GetBytes(key);
        db = Postgres.Open("accounts");
    }

    private NpgsqlCommand Cmd(string sql, params object[] args)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        for (int i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue($"@p{i}", args[i]);
        return cmd;
    }

    public TokenValidationParameters Validation => new()
    {
        ValidIssuer = Issuer, ValidAudience = Issuer, IssuerSigningKey = signing, ValidateIssuerSigningKey = true,
        ValidateAudience = true, ValidateIssuer = true, ValidateLifetime = true, RequireExpirationTime = true,
        ValidAlgorithms = [SecurityAlgorithms.HmacSha256], NameClaimType = "sub", ClockSkew = TimeSpan.Zero
    };

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public Ticket? Login(Credentials input, bool allowBootstrap)
    {
        if (Local || input.Name is not { Length: >= 1 and <= 32 } ||
            input.Password is null || input.Password.Length < minimumPasswordLength || input.Password.Length > 128
            || !Regex.IsMatch(input.Name, @"\A[\p{L}\p{N}_.-]+\z") || input.Invite?.Length > 128) return null;
        lock (sync)
        {
            Postgres.Revive(db);
            var name = input.Name;
            if (!string.IsNullOrEmpty(input.Invite))
            {
                using var count = Cmd("SELECT COUNT(*) FROM users");
                var first = (long)count.ExecuteScalar()! == 0;
                string role = "admin";
                var hash = Digest(input.Invite);
                if (first)
                {
                    if (!allowBootstrap || !CryptographicOperations.FixedTimeEquals(bootstrap, Encoding.UTF8.GetBytes(input.Invite))) return null;
                }
                else
                {
                    using var get = Cmd("SELECT role FROM invites WHERE hash=@p0 AND expires>floor(extract(epoch from now()))::bigint", hash);
                    if (get.ExecuteScalar() is not string granted) return null;
                    role = granted;
                }
                var display = string.IsNullOrWhiteSpace(input.DisplayName) ? name : input.DisplayName.Trim();
                if (!Credentials.ValidDisplayName(display) || Credentials.ReservedName(display) || !Available(display, name)) return null;
                using var tx = db.BeginTransaction();
                using var add = Cmd("INSERT INTO users(name,password,role) VALUES(@p0,@p1,@p2) ON CONFLICT DO NOTHING", name, hasher.HashPassword(name, input.Password), role);
                add.Transaction = tx;
                if (add.ExecuteNonQuery() != 1) return null;
                using var profile = Cmd("INSERT INTO profiles(login,display) VALUES(@p0,@p1) ON CONFLICT DO NOTHING", name, display);
                profile.Transaction = tx;
                if (profile.ExecuteNonQuery() != 1) return null;
                using var consume = Cmd("DELETE FROM invites WHERE hash=@p0", hash);
                consume.Transaction = tx;
                consume.ExecuteNonQuery();
                tx.Commit();
                Log(name, "가입", role);
            }
            string stamp;
            using (var cmd = Cmd("SELECT name,password,role,stamp FROM users WHERE name=@p0", name))
            using (var reader = cmd.ExecuteReader())
            {
                if (!reader.Read() || reader.GetString(2) == "disabled" ||
                    hasher.VerifyHashedPassword(name, reader.GetString(1), input.Password) == PasswordVerificationResult.Failed)
                    return null;
                name = reader.GetString(0);
                stamp = reader.GetInt64(3).ToString();
            }
            Log(name, "로그인");
            return new(new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = Issuer, Audience = Issuer, Expires = DateTime.UtcNow.AddHours(8),
                Subject = new ClaimsIdentity([new Claim("sub", name), new Claim("stamp", stamp)]),
                SigningCredentials = new(signing, SecurityAlgorithms.HmacSha256)
            }));
        }
    }

    public (string Role, string DisplayName) Identity(ClaimsPrincipal? user, string localName)
    {
        if (Local) return ("editor", localName);
        lock (sync)
        {
            Postgres.Revive(db);
            using var cmd = Cmd("SELECT role,display FROM users JOIN profiles ON login=name WHERE name=@p0 AND stamp::text=@p1", user?.Identity?.Name ?? "", user?.FindFirst("stamp")?.Value ?? "");
            using var row = cmd.ExecuteReader();
            if (!row.Read() || row.GetString(0) == "disabled") throw new HubException("다시 로그인하세요.");
            return (row.GetString(0), row.GetString(1));
        }
    }

    // Earlier posts store their author's display name. Keep those names bound to their original login.
    bool Available(string display, string login)
    {
        using var cmd = Cmd("SELECT 1 FROM previous_names WHERE display=@p0 AND login<>@p1", display, login);
        return cmd.ExecuteScalar() == null;
    }

    public string[] PreviousNames(string login)
    {
        lock (sync)
        {
            Postgres.Revive(db);
            using var cmd = Cmd("SELECT display FROM previous_names WHERE login=@p0", login);
            using var rows = cmd.ExecuteReader();
            List<string> names = [];
            while (rows.Read()) names.Add(rows.GetString(0));
            return names.ToArray();
        }
    }

    public void UpdateProfile(string actor, string login, string display, string current, string password)
    {
        if (Local || string.IsNullOrEmpty(login) || login.Length > 32 || string.IsNullOrEmpty(display) ||
            !Credentials.ValidDisplayName(display)) throw new HubException("이름은 문자, 숫자, 공백, 밑줄, 점, 하이픈으로 1~32자까지 입력하세요.");
        if (Credentials.ReservedName(display)) throw new HubException("AI가 사용하는 이름입니다. 다른 이름을 입력하세요.");
        if (current is not { Length: > 0 and <= 128 }) throw new HubException("현재 비밀번호를 입력하세요.");
        if (password == null || password.Length > 128 || password.Length > 0 && password.Length < minimumPasswordLength)
            throw new HubException($"새 비밀번호는 {minimumPasswordLength}~128자로 입력하세요.");
        lock (sync)
        {
            Postgres.Revive(db);
            using var verify = Cmd("SELECT password FROM users WHERE name=@p0 AND role<>'disabled'", actor);
            if (verify.ExecuteScalar() is not string hash || hasher.VerifyHashedPassword(actor, hash, current) == PasswordVerificationResult.Failed)
                throw new HubException("현재 비밀번호가 맞지 않습니다.");
            using var target = Cmd("SELECT role FROM users WHERE name=@p0", login);
            if (target.ExecuteScalar() is not string role || role == "admin" && login != actor)
                throw new HubException("다른 관리자 계정은 변경할 수 없습니다.");
            if (!Available(display, login)) throw new HubException("다른 회원이 사용했던 이름입니다.");
            using var tx = db.BeginTransaction();
            using var remember = Cmd("INSERT INTO previous_names SELECT display,login FROM profiles WHERE login=@p0 AND display<>@p1 COLLATE \"C\" ON CONFLICT DO NOTHING", login, display);
            remember.Transaction = tx;
            remember.ExecuteNonQuery();
            using var rename = Cmd("UPDATE profiles SET display=@p0 WHERE login=@p1 AND NOT EXISTS (SELECT 1 FROM profiles WHERE display=@p0 AND login<>@p1)", display, login);
            rename.Transaction = tx;
            if (rename.ExecuteNonQuery() != 1) throw new HubException("이미 사용 중인 이름입니다.");
            if (password.Length > 0)
            {
                using var change = Cmd("UPDATE users SET password=@p0,stamp=stamp+1 WHERE name=@p1", hasher.HashPassword(login, password), login);
                change.Transaction = tx;
                change.ExecuteNonQuery();
            }
            tx.Commit();
            Log(actor, password.Length == 0 ? "이름 변경" : "계정 정보 및 비밀번호 변경", login);
        }
    }

    public string Invite(string admin, string role)
    {
        if (Local || role is not ("viewer" or "editor" or "admin")) throw new HubException("역할을 확인하세요.");
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        lock (sync)
        {
            Postgres.Revive(db);
            using var cmd = Cmd("DELETE FROM invites WHERE expires<=floor(extract(epoch from now()))::bigint; INSERT INTO invites VALUES(@p0,@p1,floor(extract(epoch from now()))::bigint+86400)", Digest(token), role);
            cmd.ExecuteNonQuery();
            Log(admin, "초대 발급", role);
        }
        return token;
    }

    public void Change(string admin, string name, string role)
    {
        if (Local || string.IsNullOrEmpty(name) || name.Equals(admin, StringComparison.OrdinalIgnoreCase) ||
            role is not ("viewer" or "editor" or "admin" or "disabled")) throw new HubException("다른 계정과 역할을 선택하세요.");
        lock (sync)
        {
            Postgres.Revive(db);
            using var cmd = Cmd("UPDATE users SET role=@p0,stamp=stamp+1 WHERE name=@p1", role, name);
            if (cmd.ExecuteNonQuery() != 1) throw new HubException("계정을 찾을 수 없습니다.");
            Log(admin, "권한 변경", name + " · " + role);
        }
    }

    public void Log(string actor, string action, string detail = "")
    {
        lock (sync)
        {
            Postgres.Revive(db);
            using var cmd = Cmd("INSERT INTO audit(actor,action,detail,time) VALUES(@p0,@p1,@p2,to_char(now() at time zone 'UTC','YYYY-MM-DD HH24:MI:SS')); DELETE FROM audit WHERE id <= (SELECT MAX(id) FROM audit)-10000", actor, action, detail);
            cmd.ExecuteNonQuery();
        }
    }

    public void CheckBudget()
    {
        if (budget == null) return;
        lock (sync)
        {
            Postgres.Revive(db);
            using var cmd = Cmd("SELECT COALESCE(SUM(micros),0)::bigint FROM usage");
            if ((long)cmd.ExecuteScalar()! / 1000000m >= budget)
                throw new HubException("작업 공간의 누적 원격 AI 예산에 도달했습니다.");
        }
    }

    public void Meter(string actor, long tokens, decimal dollars)
    {
        lock (sync)
        {
            Postgres.Revive(db);
            using var cmd = Cmd("""
                INSERT INTO usage VALUES(@p0,1,@p1,@p2) ON CONFLICT(actor) DO UPDATE SET
                runs=usage.runs+1,tokens=usage.tokens+excluded.tokens,micros=usage.micros+excluded.micros
                """, actor, tokens, (long)(Math.Clamp(dollars, 0, 1000000) * 1000000));
            cmd.ExecuteNonQuery();
        }
    }

    public Report Dashboard(int files, int online)
    {
        lock (sync)
        {
            Postgres.Revive(db);
            using var cmd = Cmd("SELECT name,role,display FROM users JOIN profiles ON login=name; SELECT actor,action,detail,time FROM audit ORDER BY id DESC LIMIT 200; SELECT * FROM usage");
            using var r = cmd.ExecuteReader();
            List<Account> users = [];
            List<Audit> events = [];
            List<Spend> usage = [];
            while (r.Read()) users.Add(new(r.GetString(0), r.GetString(1), r.GetString(2)));
            r.NextResult();
            while (r.Read()) events.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)));
            r.NextResult();
            while (r.Read()) usage.Add(new(r.GetString(0), r.GetInt32(1), r.GetInt64(2), r.GetInt64(3) / 1000000m));
            return new(users.ToArray(), events.ToArray(), usage.ToArray(), files, online, budget);
        }
    }

    public void Backup(string folder)
    {
        lock (sync) if (Postgres.Revive(db)) Postgres.Export(db, Path.Combine(folder, "accounts.db"), true);
            else throw Postgres.Unavailable();
    }

    public void Dispose() => db.Dispose();
}
