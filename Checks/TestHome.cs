using System.IO;
using Npgsql;

internal static class TestHome
{
    // Every server started on a new folder creates its own PostgreSQL schemas. Remove them with the folder.
    // Only ids written inside this temporary folder are used, so other teams' data stays untouched.
    internal static void Delete(DirectoryInfo home)
    {
        var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        if (!string.Equals(home.Parent?.FullName, temp, StringComparison.OrdinalIgnoreCase)) throw new IOException("임시 폴더가 아닙니다 · " + home.FullName);
        try
        {
            var ids = home.EnumerateFiles("postgres.id", SearchOption.AllDirectories)
                .Select(f => Guid.ParseExact(File.ReadAllText(f.FullName).Trim(), "N").ToString("N")).ToArray();
            if (ids.Length > 0) Drop(ids);
        }
        // Leftover schemas must not hide the result of the check itself.
        catch (Exception ex) when (ex is NpgsqlException or IOException or FormatException or TimeoutException)
        {
            Console.Error.WriteLine("테스트 스키마 정리 실패 · " + ex.Message);
        }
        home.Delete(true);
    }

    static void Drop(string[] ids)
    {
        var config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CollivonDb", "postgres.conf");
        using var db = new NpgsqlConnection(Environment.GetEnvironmentVariable("COLLIVON_POSTGRES") ?? File.ReadAllText(config).Trim());
        db.Open();
        foreach (var id in ids)
        {
            List<string> schemas = [];
            using (var find = new NpgsqlCommand("SELECT nspname::text FROM pg_namespace WHERE starts_with(nspname::text,@prefix)", db))
            {
                find.Parameters.AddWithValue("prefix", $"cv_{id}_");
                using var rows = find.ExecuteReader();
                while (rows.Read()) schemas.Add(rows.GetString(0));
            }
            // One statement each keeps a large room below the server's lock limit.
            foreach (var schema in schemas)
            {
                using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", db);
                drop.ExecuteNonQuery();
            }
        }
    }
}
